// Visual Studio 2022 x64 Native Tools, Windows 10 SDK, no VF headers or libraries.
// cl /nologo /std:c++17 /EHsc /utf-8 /W4 Station.cpp
// Station.exe "..\.." "reference.png" "image.png"
// Keep a Station alive between frames. Call Load, Warm, then Inspect on one background thread.
// Replace ReadImage with the camera callback's real buffer and dimensions. Do not reuse pixels
// until the copy has finished. Recreate the station after any transport failure. Never retry a part.
#define NOMINMAX
#include <windows.h>
#include <wincodec.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Data.Json.h>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <vector>
#include <algorithm>
#include <cstring>
#include <stdexcept>
#include <memory>
#include <cwctype>
#pragma comment(lib, "windowsapp.lib")
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")

using namespace winrt;
using namespace Windows::Data::Json;
namespace fs = std::filesystem;
using std::runtime_error;

struct Frame {
    const unsigned char* data;
    size_t bytes;
    UINT width, height, stride; // stride includes padding bytes
    std::wstring format;
    void Validate() const {
        auto channels = (format == L"RGB8" || format == L"BGR8") ? 3u : 1u;
        if (channels == 1 && format != L"Mono8" && format != L"BayerRG8" && format != L"BayerGB8")
            throw runtime_error("Unsupported pixel format.");
        if (!data || !width || !height || width > 65536 || height > 65536 ||
            stride < channels * width || stride > (1u << 20) ||
            uint64_t(stride) * height != bytes || bytes > (1u << 30) ||
            (format != L"Mono8" && uint64_t(width) * height > 100000000))
            throw runtime_error("Invalid image dimensions, stride or buffer length.");
    }
};

class Station {
    handle process, input, output;
    std::string pending;
    DWORD timeout = 30000;
    bool ready = false;

    void Start(const fs::path& kit) {
        SECURITY_ATTRIBUTES sa{sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE};
        handle childIn, childOut;
        check_bool(CreatePipe(childIn.put(), input.put(), &sa, 65536));
        check_bool(CreatePipe(output.put(), childOut.put(), &sa, 65536));
        check_bool(SetHandleInformation(input.get(), HANDLE_FLAG_INHERIT, 0));
        check_bool(SetHandleInformation(output.get(), HANDLE_FLAG_INHERIT, 0));
        handle error{CreateFileW(L"NUL", GENERIC_WRITE, FILE_SHARE_WRITE | FILE_SHARE_READ, &sa,
                                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)};
        if (!error) throw_last_error();

        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
        startup.StartupInfo.hStdInput = childIn.get();
        startup.StartupInfo.hStdOutput = childOut.get();
        startup.StartupInfo.hStdError = error.get();
        HANDLE inherit[]{childIn.get(), childOut.get(), error.get()};
        SIZE_T n = 0;
        InitializeProcThreadAttributeList(nullptr, 1, 0, &n);
        std::vector<unsigned char> attr(n);
        startup.lpAttributeList = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attr.data());
        check_bool(InitializeProcThreadAttributeList(startup.lpAttributeList, 1, 0, &n));
        std::unique_ptr<_PROC_THREAD_ATTRIBUTE_LIST, decltype(&DeleteProcThreadAttributeList)>
            cleanup(startup.lpAttributeList, &DeleteProcThreadAttributeList);
        check_bool(UpdateProcThreadAttribute(startup.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                                            inherit, sizeof(inherit), nullptr, nullptr));
        auto exe = kit / L"CuttingWorker.exe";
        auto cmd = L"\"" + exe.wstring() + L"\" run-station \"" + (kit / L"Project/project.json").wstring() + L"\"";
        PROCESS_INFORMATION pi{};
        check_bool(CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, TRUE,
                                  CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT, nullptr, kit.c_str(),
                                  &startup.StartupInfo, &pi));
        process.attach(pi.hProcess);
        CloseHandle(pi.hThread);
    }

    void Send(const JsonObject& request) {
        auto line = to_string(request.Stringify()) + "\n";
        if (line.size() > 16384) throw runtime_error("Oversize command.");
        DWORD sent = 0;
        check_bool(WriteFile(input.get(), line.data(), DWORD(line.size()), &sent, nullptr));
        if (sent != line.size()) throw runtime_error("Incomplete write.");
    }

    JsonObject Next(ULONGLONG deadline) {
        for (;;) {
            if (GetTickCount64() > deadline) throw runtime_error("Station timeout. Do not release this part.");
            auto eol = pending.find('\n');
            if (eol != std::string::npos) {
                auto reply = JsonObject::Parse(to_hstring(pending.substr(0, eol)));
                pending.erase(0, eol + 1);
                if (reply.GetNamedString(L"Protocol") != L"VFStation1") throw runtime_error("Wrong protocol.");
                if (reply.GetNamedValue(L"Error").ValueType() != JsonValueType::Null)
                    throw runtime_error(to_string(reply.GetNamedString(L"Error")));
                return reply;
            }
            if (pending.size() > (16u << 20)) throw runtime_error("Oversize response.");
            DWORD available = 0;
            check_bool(PeekNamedPipe(output.get(), nullptr, 0, nullptr, &available, nullptr));
            if (!available) { Sleep(1); continue; }
            char bytes[32768];
            DWORD read = 0;
            check_bool(ReadFile(output.get(), bytes, std::min(available, DWORD(sizeof(bytes))), &read, nullptr));
            if (!read) throw runtime_error("Worker closed the result stream.");
            pending.append(bytes, read);
        }
    }

    JsonObject Submit(bool warm, UINT sequence, Frame f) {
        f.Validate();
        GUID id{};
        check_hresult(CoCreateGuid(&id));
        wchar_t raw[40]{};
        StringFromGUID2(id, raw, 40);
        std::wstring name = L"Local\\VFStation-";
        for (wchar_t c : raw) if (iswxdigit(c)) name += c;
        handle mapping{CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, DWORD(f.bytes), name.c_str())};
        if (!mapping) throw_last_error();
        if (GetLastError() == ERROR_ALREADY_EXISTS) throw runtime_error("Shared memory name collision.");
        auto view = MapViewOfFile(mapping.get(), FILE_MAP_WRITE, 0, 0, f.bytes);
        if (!view) throw_last_error();
        std::unique_ptr<void, decltype(&UnmapViewOfFile)> unmap(view, &UnmapViewOfFile);
        std::memcpy(view, f.data, f.bytes);
        JsonObject cmd;
        cmd.SetNamedValue(L"Action", JsonValue::CreateStringValue(warm ? L"warm" : L"inspect"));
        cmd.SetNamedValue(L"Mapping", JsonValue::CreateStringValue(name));
        cmd.SetNamedValue(L"Width", JsonValue::CreateNumberValue(f.width));
        cmd.SetNamedValue(L"Height", JsonValue::CreateNumberValue(f.height));
        cmd.SetNamedValue(L"Stride", JsonValue::CreateNumberValue(f.stride));
        cmd.SetNamedValue(L"Format", JsonValue::CreateStringValue(f.format));
        cmd.SetNamedValue(L"Sequence", JsonValue::CreateNumberValue(sequence));
        auto deadline = GetTickCount64() + timeout;
        Send(cmd);
        // The mapping remains live and immutable for all warm-up passes or one production frame.
        for (;;) {
            auto reply = Next(deadline);
            auto state = reply.GetNamedString(L"State");
            if (warm && state == L"WarmingUp") {
                std::cout << "Warm-up " << reply.GetNamedNumber(L"Completed") << "\n";
                continue;
            }
            if (state != L"Ready") throw runtime_error("Unexpected worker state.");
            if (warm) {
                if (!reply.GetNamedObject(L"WarmUp").GetNamedBoolean(L"Stable"))
                    throw runtime_error("Unstable warm-up.");
                return reply;
            }
            auto result = reply.GetNamedObject(L"Result");
            if (result.GetNamedNumber(L"Sequence") != sequence || result.GetNamedNumber(L"Width") != f.width ||
                result.GetNamedNumber(L"Height") != f.height || result.GetNamedString(L"FrameId").empty())
                throw runtime_error("Result does not match this frame.");
            if (!result.GetNamedBoolean(L"Success"))
                throw runtime_error(to_string(result.GetNamedString(L"Error", L"Inspection failed.")));
            return result; // IsOk can still be null when no decision was configured.
        }
    }
public:
    ~Station() {
        input.close();
        if (process && WaitForSingleObject(process.get(), 1500) == WAIT_TIMEOUT) {
            TerminateProcess(process.get(), 1);
            WaitForSingleObject(process.get(), 3000);
        }
    }

    void Load(const fs::path& folder) {
        if (process) throw runtime_error("Use a new station when switching products.");
        auto kit = fs::absolute(folder);
        std::ifstream file(kit / L"station.json", std::ios::binary);
        if (!file) throw runtime_error("Missing station.json.");
        std::string text{std::istreambuf_iterator<char>(file), {}};
        if (text.compare(0, 3, "\xef\xbb\xbf") == 0) text.erase(0, 3);
        auto options = JsonObject::Parse(to_hstring(text));
        auto ms = options.GetNamedNumber(L"TimeoutMs", 30000);
        if (!(ms >= 100 && ms <= 600000)) throw runtime_error("Invalid TimeoutMs.");
        timeout = DWORD(ms);
        Start(kit);
        JsonObject load;
        load.SetNamedValue(L"Action", JsonValue::CreateStringValue(L"load"));
        load.SetNamedValue(L"Options", options);
        Send(load);
        if (Next(GetTickCount64() + timeout).GetNamedString(L"State") != L"WarmingUp")
            throw runtime_error("Expected a warm-up request.");
    }
    void Warm(Frame standard) {
        if (!process || ready) throw runtime_error("Load a fresh project before warm-up.");
        Submit(true, 0, standard);
        ready = true;
    }
    JsonObject Inspect(UINT sequence, Frame frame) {
        if (!ready) throw runtime_error("Inspection refused until ready.");
        ready = false;
        auto result = Submit(false, sequence, frame);
        ready = true;
        return result;
    }
};

// Offline sample source only. For production pass a Frame directly to Warm and Inspect.
Frame ReadImage(const fs::path& path, std::vector<unsigned char>& pixels) {
    com_ptr<IWICImagingFactory> factory;
    check_hresult(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(factory.put())));
    com_ptr<IWICBitmapDecoder> decoder;
    check_hresult(factory->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, decoder.put()));
    com_ptr<IWICBitmapFrameDecode> image;
    check_hresult(decoder->GetFrame(0, image.put()));
    UINT w, h;
    check_hresult(image->GetSize(&w, &h));
    WICPixelFormatGUID fmt{};
    check_hresult(image->GetPixelFormat(&fmt));
    std::wstring format;
    if (fmt == GUID_WICPixelFormat8bppGray) format = L"Mono8";
    else if (fmt == GUID_WICPixelFormat24bppBGR) format = L"BGR8";
    else if (fmt == GUID_WICPixelFormat24bppRGB) format = L"RGB8";
    else throw runtime_error("Use an 8-bit gray or 24-bit color sample.");
    UINT stride = w * (format == L"Mono8" ? 1u : 3u);
    if (!w || !h || w > 65536 || h > 65536 || uint64_t(stride) * h > (1u << 30))
        throw runtime_error("Invalid sample dimensions.");
    pixels.resize(size_t(stride) * h);
    check_hresult(image->CopyPixels(nullptr, stride, UINT(pixels.size()), pixels.data()));
    return {pixels.data(), pixels.size(), w, h, stride, format};
}

int wmain(int argc, wchar_t** argv) {
    if (argc != 4) {
        std::cerr << "Usage: Station.exe <kit directory> <warm-up image> <inspection image>\n";
        return 1;
    }
    try {
        init_apartment();
        Station station;
        std::vector<unsigned char> buffer;
        station.Load(argv[1]);
        station.Warm(ReadImage(argv[2], buffer));
        auto result = station.Inspect(1, ReadImage(argv[3], buffer));
        std::cout << to_string(result.Stringify()) << '\n';
        auto decision = result.GetNamedValue(L"IsOk");
        if (decision.ValueType() == JsonValueType::Null) return 3;
        return decision.GetBoolean() ? 0 : 2;
    }
    catch (const hresult_error& ex) { std::cerr << to_string(ex.message()) << '\n'; }
    catch (const std::exception& ex) { std::cerr << ex.what() << '\n'; }
    return 1;
}
