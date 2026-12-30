"""Stage/ZIP VisionForge from current source. No dependency on previous install directories."""
from pathlib import Path
import argparse,hashlib,json,os,re,shutil,subprocess,xml.etree.ElementTree as ET,zipfile
parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('--vc-redist',type=Path,help='Local x64 Microsoft.VC*.CRT redistribution directory for the portable runtime.')
parser.add_argument('--stage-only',action='store_true');parser.add_argument('--zip-only',action='store_true');parser.add_argument('--dotnet-root',default=os.environ.get('DOTNET_ROOT',''));parser.add_argument('--evidence-root',help='Opt in to staging local acceptance evidence. Omit for customer packages.');parser.add_argument('--publish-root',type=Path,help='Root of five independent dotnet publish directories named after their projects.');parser.add_argument('--variant',help='Name an independent package of the same product version.');args=parser.parse_args()
root=Path(__file__).resolve().parent.parent;props=ET.parse(root/'build/Version.props');version=props.find('.//VisionProductVersion').text;name=props.find('.//VisionProductName').text
if args.variant and not re.fullmatch('[a-z0-9]+(?:-[a-z0-9]+)*',args.variant):parser.error('Invalid package variant')
variant='-'+args.variant if args.variant else ''
folder=f'VisionForge-{version}{variant}-win-x64';target=root/'artifacts'/folder
def sha(p):
 with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()

def assemble_publish_outputs(publish_root):
 desktop=publish_root/'VisionPlatform.Editor.Wpf'
 console=publish_root/'VisionPlatform.Console'
 host=publish_root/'VisionPlatform.RuntimeHost'
 worker=publish_root/'VisionPlatform.BoqWorker'
 station=publish_root/'VisionForge.StationTest'
 assert not target.exists(),'Refuse to overwrite an existing release directory'
 assert not (target.parent/(folder+'.zip')).exists(),'Refuse to overwrite an existing release archive'
 for directory,launcher in ((desktop,'VisionStudio'),(console,'VisionPlatform.Console'),(host,'VisionPlatform.RuntimeHost'),(worker,'VisionPlatform.BoqWorker')):
  assert (directory/(launcher+'.exe')).is_file(),f'Missing published launcher: {directory}/{launcher}.exe'
 shared=desktop/'WindowsBase.dll'
 assert shared.is_file(),'Missing WindowsDesktop WindowsBase.dll'
 files={file.relative_to(desktop):file for file in desktop.rglob('*') if file.is_file()}
 for filename in ('VisionForge.Viewer.dll','station-test-host.bin','VisionForge.StationTest.dll',
                  'VisionForge.StationTest.runtimeconfig.json','VisionForge.StationTest.deps.json'):
  assert (station/filename).is_file(),f'Missing station test output: {filename}'
  files[Path(filename)]=station/filename
 assert sha(station/'VisionForge.SDK.dll')==sha(desktop/'VisionForge.SDK.dll'),'Mismatched SDK builds'
 for directory in (console,host,worker):
  for file in directory.rglob('*'):
   if not file.is_file():continue
   path=file.relative_to(directory)
   if path not in files:
    files[path]=file
   elif sha(file)!=sha(files[path]):
    # The headless runtime publishes a smaller WindowsBase facade. The desktop loader needs its implementation.
    assert path==Path('WindowsBase.dll') and file.stat().st_size<shared.stat().st_size,f'Conflicting publish file: {path}'
 for path,file in files.items():
  if path.suffix.lower()=='.lib' and path.name.lower().startswith('onnxruntime'):continue
  destination=target/path
  destination.parent.mkdir(parents=True,exist_ok=True)
  shutil.copy2(file,destination)


# App-local native libraries for ONNX and OCR on PCs without Visual Studio.
# Only use a redistributable CRT directory, never the developer machine's System32.
def include_desktop_crt():
 names=('vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','msvcp140_1.dll')
 if args.vc_redist:
  choices=[args.vc_redist]
 else:
  choices=[]
  if os.environ.get('VCToolsRedistDir'):
   choices.extend(Path(os.environ['VCToolsRedistDir']).glob('x64/Microsoft.VC*.CRT'))
  for key in ('ProgramFiles','ProgramFiles(x86)'):
   if os.environ.get(key):
    choices.extend((Path(os.environ[key])/'Microsoft Visual Studio').glob('*/*/VC/Redist/MSVC/*/x64/Microsoft.VC*.CRT'))
  choices=sorted(choices,key=lambda p:p.parents[1].name,reverse=True)
 for folder in choices:
  if folder.parent.name.lower()!='x64' or not re.fullmatch(r'Microsoft\.VC[0-9]+\.CRT',folder.name):continue
  if all((folder/name).is_file() for name in names):
   for name in names:shutil.copy2(folder/name,target/name)
   return
 if args.vc_redist:raise ValueError('Specify the x64 Microsoft.VC*.CRT folder containing the four redistributable runtime DLLs.')
 print('Warning: no x64 Visual C++ redist found. Standalone export will be unavailable. Use --vc-redist to include it.')

identity=json.loads((root/'build/source-manifest.json').read_text(encoding='utf-8-sig'))
for row in identity['files']:assert sha(root/row['path'])==row['sha256'],'Source changed after build: '+row['path']
if args.publish_root:
 assert not args.zip_only,'--publish-root cannot be combined with --zip-only'
 assemble_publish_outputs(args.publish_root.resolve())
assert (target/'VisionStudio.exe').is_file(),'Publish to a new VisionForge directory first'
runtime_config=json.loads((target/'VisionStudio.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
included_frameworks={framework['name']:framework['version'] for framework in runtime_config['includedFrameworks']}
runtime_version=included_frameworks['Microsoft.NETCore.App']
assert included_frameworks['Microsoft.WindowsDesktop.App']==runtime_version,'Mismatched desktop and core runtime versions'
if not args.zip_only:
 assert (target/'standalone-host.bin').is_file(),'Re-publish the WPF project with its standalone launcher.'
 for asset in ['cutting-host.bin','station-test-host.bin','VisionForge.SDK.dll','VisionForge.Viewer.dll']:
  assert (target/asset).is_file(),f'Missing station component: {asset}'
 shutil.copytree(root/'samples/StationKit',target/'StationKit',dirs_exist_ok=True,
                 ignore=shutil.ignore_patterns('bin','obj','__pycache__','.*'))
 include_desktop_crt()
 shutil.copy2(target/'VisionStudio.exe',target/'VisionForge.exe')
 for source,dest in [('Examples','Examples'),('samples','Samples'),('AIExamples','AIExamples'),('docs','docs'),('components','components'),('third_party/licenses','licenses'),('licenses/phase4b','licenses/phase4b')]:
  shutil.copytree(root/source,target/dest,dirs_exist_ok=True,ignore=shutil.ignore_patterns('StationKit') if source=='samples' else None)
 # The portable archive has a different layout from the public source tree.
 public_source=f'https://github.com/martinmack233/VisionForge/blob/v{version}/source/'
 for article in (target/'docs').rglob('*.md'):
  before=article.read_text(encoding='utf-8-sig')
  relative=article.relative_to(target/'docs')
  home='../'*len(relative.parts)
  after=before.replace(']('+home+'README.md',']('+public_source+'README.md')
  after=after.replace(']('+home+'src/',']('+public_source+'src/')
  after=after.replace(']('+home+'samples/StationKit/',']('+home+'StationKit/')
  after=after.replace(']('+home+'samples/',']('+home+'Samples/')
  if after!=before:article.write_text(after,encoding='utf-8')
 # Rebuild the assistant kit from this binary. A release must never inherit a stale operator list.
 from native_guide import build_guide
 build_guide(target/'VisionPlatform.Console.exe', target/'docs/VF-AI', identity['sha256'])
 adapter=target/'CameraAdapters/Boq'
 adapter.mkdir(parents=True,exist_ok=True)
 (adapter/'README.txt').write_text('自备博峤 SDK 及其依赖放在此目录。独立相机进程 VisionPlatform.BoqWorker.exe 位于程序根目录。\n',encoding='utf-8')
 gateway=target/'tools/ros2_gateway';gateway.mkdir(parents=True,exist_ok=True)
 for file in ('gateway.py','ros_provider.py','verify_simulation.py'):
  shutil.copy2(root/'tools/ros2_gateway'/file,gateway/file)
 for component in ['CvInspect','Nodify']:shutil.copy2(root/'third_party'/component/'LICENSE',target/'licenses'/(component+'-LICENSE.txt'))
 shutil.copy2(root/'third_party/CvInspect/THIRD-PARTY-NOTICES.md',target/'licenses/CvInspect-THIRD-PARTY-NOTICES.md')
 nuget_cache=Path(os.environ.get('NUGET_PACKAGES') or Path.home()/'.nuget/packages')
 for package,package_version in [('Microsoft.Extensions.Logging.Abstractions','8.0.3'),('Microsoft.Extensions.DependencyInjection.Abstractions','8.0.2')]:
  notices=target/'licenses'/f'{package}-{package_version}'
  notices.mkdir(parents=True,exist_ok=True)
  for filename in ['LICENSE.TXT','THIRD-PARTY-NOTICES.TXT']:
   shutil.copy2(nuget_cache/package.lower()/package_version/filename,notices/filename)
 versions=json.loads((root/'src/VisionPlatform.Algorithms/packages.lock.json').read_text(encoding='utf-8'))['dependencies']['net10.0']
 for package,license_file,notice_file in [('Microsoft.ML.OnnxRuntime','LICENSE','ThirdPartyNotices.txt'),('Microsoft.ML.OnnxRuntime.Managed','LICENSE.txt','ThirdPartyNotices.txt'),('System.Numerics.Tensors','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')]:
  package_version=versions[package]['resolved']
  notices=target/'licenses'/f'{package}-{package_version}'
  notices.mkdir(parents=True,exist_ok=True)
  for filename in (license_file,notice_file):
   shutil.copy2(nuget_cache/package.lower()/package_version/filename,notices/filename)
 sdk=Path(args.dotnet_root);assert (sdk/'LICENSE.txt').is_file(),'Specify --dotnet-root for .NET notices; no SDK is installed automatically'
 (target/'licenses/dotnet10').mkdir(parents=True,exist_ok=True)
 for f in ['LICENSE.txt','ThirdPartyNotices.txt']:shutil.copy2(sdk/f,target/'licenses/dotnet10'/f)
 shutil.copy2(root/'build/source-manifest.json',target/'source-manifest.json')
 provenance=json.loads((root/'resources/tessdata/provenance.json').read_text(encoding='utf-8-sig'))
 for model in (provenance['model'],provenance['simplifiedChineseModel']):
  data=target/'tessdata'/model['file']
  assert data.stat().st_size==model['bytes'] and sha(data)==model['sha256'],f'Invalid packaged OCR language file: {data}'
 shutil.copy2(root/'resources/tessdata/provenance.json',target/'tessdata/provenance.json')
 bom=json.loads((root/'build/component-baseline.json').read_text(encoding='utf-8-sig'));bom.update(product_name=name,product_version=version,source_identity=identity['sha256'],source_state=identity['sourceState'])
 for c in bom['components']:
  if c['id'] in ['visionstudio.core','visionstudio.boq-adapter']:c['version']=version
  if c['id']=='visionstudio.core':c['runtime']=runtime_version
  if c['id']=='visionstudio.boq-adapter':
   worker_config=json.loads((target/'VisionPlatform.BoqWorker.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
   c['worker_runtime']=next(f['version'] for f in worker_config['includedFrameworks'] if f['name']=='Microsoft.NETCore.App')
 for package in bom['third_party']:
  if package['name']=='.NET runtime':package['version']=runtime_version
  if package['name'] in ('Microsoft.ML.OnnxRuntime','Microsoft.ML.OnnxRuntime.Managed','System.Numerics.Tensors'):
   package['version']=versions[package['name']]['resolved']
 bom['brand_compatibility']=dict(primary_launcher='VisionForge.exe',legacy_launcher='VisionStudio.exe',internal_assemblies_renamed=False,configuration_root_unchanged='%LOCALAPPDATA%/VisionStudio',project_schema_changed=False)
 (target/'component-manifest.json').write_text(json.dumps(bom,ensure_ascii=False,indent=2),encoding='utf-8')
 packages=target/'ProjectPackages';packages.mkdir(exist_ok=True)
 for example in ['operators-contrast-edges','operators-matrix-warp','operators-random-logic','operators-file-read','operators-tcp-request','operators-modbus-tcp','collection-multi-ocr','collection-blob-measure','template-follow','calibration-color','calibration-camera','calibration-workbench','ros2-simulation','image-filter-methods','contour-envelope-geometry','image-management-roundtrip','ocr-chinese-excel']+[p.name for p in sorted((root/'Examples').glob('beginner-*')) if p.is_dir()]:
  output=packages/(example+'.vspkg')
  if output.exists():continue
  p=subprocess.run([str(target/'VisionPlatform.Console.exe'),'package-export',str(target/'Examples'/example/'project.json'),str(output)],cwd=target,capture_output=True,text=True,encoding='utf-8',timeout=30)
  assert p.returncode==0,f'{example}: {p.stderr}'
 (target/'README.txt').write_text(f'''{name} {version} / Windows x64 / .NET {runtime_version} self-contained
启动本目录 VisionForge.exe。VisionStudio.exe为兼容启动名，内部DLL与配置目录保持原标识。
第一次运行点「进入首页 → 打开亮块练习副本 → 运行 F5」。无需相机、Python 或模型。
在「筛选亮块」的结果中看目标数量 3，底栏应为 OK。切到参数，最小面积改成 2000，再运行应为 1 和 NG。改回 100 重新运行即可恢复。
从旧版升级或首次试跑，请阅读 docs/{version}-升级与首检.md。
先读 docs/使用与接入/00-文档入口与能力边界.md。运行不需要旁边放源码目录。
核心传统视觉与文件夹虚拟相机不需要Python/GPU/厂商SDK。YOLO节点可使用内置ONNX CPU运行用户导入的兼容检测模型。
不会自动pip、下载模型、训练、连接硬件或发送生产通信。
PT/ONNX模型、训练用YOLOStudio/Python环境、博峤SDK/驱动及业务数据库由用户按需准备。
方案示例的通信需显式本机测试；静态通信包端口为1，默认Modbus示例只读。
新旧启动名共用原有 %LOCALAPPDATA%\\VisionStudio 设置，不搬移或清空用户数据。
首页 → 视觉标定：相机内参或眼在手外标定；设备管理 → 相机 / 机械臂：采图或读取状态。操作与现场复验见 docs/视觉标定现场操作.md。
组件及许可证见 component-manifest.json 和 licenses。
0.6.5 图像管理、Excel 与离线中英文 OCR 见 docs/0.6.5-图像管理与中文OCR.md。
''',encoding='utf-8')
if args.evidence_root:
 verify=target/'verification/brand-release';verify.mkdir(parents=True,exist_ok=True);evidence=root/args.evidence_root
 for child in ['regression-final','examples-final','communications-final','ui-final','native-ui','published']:
  source=evidence/child
  if source.exists():
   for f in source.iterdir():
    if f.is_file() and f.suffix.lower() in {'.json','.trx','.png','.jpg','.txt','.log'} and f.name!='machine.json':shutil.copy2(f,verify/(child+'-'+f.name))
 for filename in ['validation-summary.json','cleanup-result.json','build-final.log','restore-final.log','regression-final.log','release-note.md']:
  if (evidence/filename).is_file():shutil.copy2(evidence/filename,verify/filename)
# Catch stale files and incompatible runtime layouts before signing the file list.
for required in ['VisionPlatform.BoqWorker.exe','onnxruntime.dll','OpenCvSharpExtern.dll','coreclr.dll','PresentationFramework.dll','Samples/phase3c/large-8192x10000.png']:
 assert (target/required).is_file(),f'Missing portable dependency: {required}'
assert not (target/'CameraAdapters/Boq/coreclr.dll').exists(),'Duplicate camera runtime'
assert not (target/'Samples/phase3c/large-8192x10000.bmp').exists(),'Stale large BMP'
assert not list(target.rglob('onnxruntime*.lib')),'Unexpected ONNX developer libraries'
for launcher in ('VisionPlatform.BoqWorker','VisionPlatform.Console','VisionPlatform.RuntimeHost'):
 config=json.loads((target/(launcher+'.runtimeconfig.json')).read_text(encoding='utf-8'))['runtimeOptions']
 assert any(f['name']=='Microsoft.NETCore.App' and f['version']==runtime_version for f in config['includedFrameworks']),launcher
 probe=subprocess.run([str(target/(launcher+'.exe')),'--version'],cwd=target,capture_output=True,timeout=20)
 assert probe.returncode==0 and version.encode() in probe.stdout and identity['sha256'].encode() in probe.stdout,f'Stale or broken launcher: {launcher}'
excluded_extensions={'.pt','.pth','.onnx','.db','.sqlite','.sqlite3','.pfx','.p12','.key'}
excluded_names={'boqapi_csharp.dll','machine-v1.json','workspace-state.json','.venv','__pycache__','.git'}
for entry in target.rglob('*'):
 assert not entry.is_symlink() and not entry.is_junction(),f'Linked package entry: {entry}'
 assert entry.suffix.lower() not in excluded_extensions and entry.name.lower() not in excluded_names and not entry.name.lower().startswith('.env'),f'Excluded package entry: {entry}'
manifest=target/'file-sha256.json';manifest.write_text(json.dumps([dict(path=f.relative_to(target).as_posix(),sha256=sha(f),bytes=f.stat().st_size) for f in sorted(target.rglob('*')) if f.is_file() and f!=manifest],ensure_ascii=False,indent=2),encoding='utf-8')
archive=root/'artifacts'/(folder+'.zip')
if not args.stage_only:
 assert not archive.exists(),'Refuse to overwrite archive; validate any previous unpublished output explicitly'
 with zipfile.ZipFile(archive,'x',zipfile.ZIP_DEFLATED,compresslevel=6) as z:
  for f in sorted(target.rglob('*')):
   if f.is_file():z.write(f,folder+'/'+f.relative_to(target).as_posix())
 with zipfile.ZipFile(archive) as z:assert z.testzip() is None,'Archive CRC failure'
 (archive.parent/(archive.name+'.sha256')).write_text(sha(archive)+'  '+archive.name+'\n',encoding='ascii')
summary=dict(product_name=name,version=version,directory=str(target),exe=str(target/'VisionForge.exe'),legacy_exe=str(target/'VisionStudio.exe'),source_hash=identity['sha256'],source_commit=identity['sourceCommit'],source_state=identity['sourceState'],archive=str(archive) if archive.exists() else None,archive_sha256=sha(archive) if archive.exists() else None,clean_windows_verified=False,real_hardware_verified=False)
(root/'artifacts'/(folder+'-delivery.json')).write_text(json.dumps(summary,ensure_ascii=False,indent=2),encoding='utf-8');print(json.dumps(summary,ensure_ascii=False,indent=2))
