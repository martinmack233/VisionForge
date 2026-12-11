"""VisionForge ROS 2 read-only gateway with a separate local simulation provider."""

import argparse
import asyncio
import ipaddress
import json
import math
import re
import struct
import time
import uuid
from datetime import datetime, timedelta, timezone


VERSION = 1
MAX_FRAME = 65536
MAX_CLIENTS = 8
MAX_JOINTS = 128
SIMULATION = 'simulation'
READ_ONLY = 'ros2-readonly'
PATH = re.compile(r'/?[A-Za-z_][A-Za-z_0-9]*(?:/[A-Za-z_][A-Za-z_0-9]*)*')
FRAME = re.compile(r'[A-Za-z_][A-Za-z_0-9.\-]*(?:/[A-Za-z_][A-Za-z_0-9.\-]*)*')


class RequestError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def utc_now():
    return datetime.now(timezone.utc)


def valid_name(value, pattern):
    return isinstance(value, str) and len(value) <= 128 and pattern.fullmatch(value) is not None


def uint(value):
    return type(value) is int and 0 <= value <= 9_223_372_036_854_775_807


def require_shape(value, keys):
    if not isinstance(value, dict) or value.keys() != set(keys):
        raise RequestError('bad_payload', 'Invalid request fields.')


def finite(value):
    return type(value) in (int, float) and -1e300 <= value <= 1e300 and math.isfinite(value)


def identity(value):
    try:
        parsed = uuid.UUID(value) if isinstance(value, str) and len(value) == 36 else None
    except ValueError:
        parsed = None
    if parsed is None or parsed.int == 0:
        raise RequestError('bad_identity', 'A valid nonzero identity is required.')
    return str(parsed)


def utc_time(value):
    try:
        parsed = datetime.fromisoformat(value) if isinstance(value, str) and len(value) <= 40 else None
        if parsed is not None and parsed.utcoffset() is not None:
            return parsed.astimezone(timezone.utc)
    except (ValueError, OverflowError):
        pass
    raise RequestError('bad_timestamp', 'A timezone-aware timestamp is required.')


def vector(fields, keys):
    require_shape(fields, keys)
    values = [fields[key] for key in keys]
    if not all(finite(value) for value in values):
        raise RequestError('bad_coordinates', 'Coordinates must be finite numbers.')
    return values


def validate_candidate(payload, config, last_capture):
    require_shape(payload, ('runId', 'source', 'expiresUtc', 'pixel', 'pose'))
    src = payload['source']
    require_shape(src, ('frameId', 'coordinateSpace', 'capturedUtc', 'originX', 'originY', 'width', 'height'))
    run = identity(payload['runId'])
    frame = identity(src['frameId'])
    width, height = src['width'], src['height']
    if not uint(width) or not uint(height) or not (1 <= width <= 1000000 and 1 <= height <= 1000000):
        raise RequestError('bad_frame', 'The source frame size is invalid.')
    space = src['coordinateSpace']
    if not isinstance(space, str) or not space.strip() or len(space) > 128:
        raise RequestError('bad_frame', 'The source frame needs a coordinate space.')
    origin_x, origin_y = src['originX'], src['originY']
    if not finite(origin_x) or not finite(origin_y):
        raise RequestError('bad_frame', 'The source frame origin is invalid.')
    captured, expires = utc_time(src['capturedUtc']), utc_time(payload['expiresUtc'])
    now = utc_now()
    if expires <= now or expires <= captured or expires - captured > timedelta(seconds=10) or captured > now + timedelta(seconds=2):
        raise RequestError('expired_candidate', 'The frame or candidate validity period is unsuitable.')
    if last_capture is not None and captured < last_capture:
        raise RequestError('stale_frame', 'A more recent source frame was already accepted in this session.')
    pixel, pose = payload['pixel'], payload['pose']
    if (pixel is None) == (pose is None):
        raise RequestError('bad_target', 'Set exactly one pixel or metric pose candidate.')
    if pixel is not None:
        require_shape(pixel, ('coordinateSpace', 'x', 'y'))
        x, y = pixel['x'], pixel['y']
        if pixel['coordinateSpace'] != space or not finite(x) or not finite(y) or not (
                origin_x <= x < origin_x + width and origin_y <= y < origin_y + height):
            raise RequestError('bad_target', 'The pixel is outside its source frame or coordinate space.')
    else:
        require_shape(pose, ('baseFrame', 'toolFrame', 'position', 'rotation'))
        if pose['baseFrame'] != config['baseFrame'] or pose['toolFrame'] != config['toolFrame']:
            raise RequestError('frame_mismatch', 'The metric pose must use the configured base and tool frames.')
        vector(pose['position'], ('x', 'y', 'z'))
        q = vector(pose['rotation'], ('x', 'y', 'z', 'w'))
        if abs(sum(value * value for value in q) - 1) > 1e-4:
            raise RequestError('bad_rotation', 'The candidate quaternion must have unit length.')
    return run, frame, captured, expires, now


def stamp(seconds, nanoseconds, clock):
    return dict(seconds=seconds, nanoseconds=nanoseconds, clock=clock)


class SimulationProvider:
    def __init__(self, config):
        self.config = config
        self.started = time.monotonic()

    def read(self):
        elapsed = time.monotonic() - self.started
        revision = int(elapsed * 10)
        source_time = stamp(revision // 10, (revision % 10) * 100_000_000, 'simulation')
        now = utc_now().isoformat()
        # Unordered names deliberately make the examples independent of joint array positions.
        joints = [dict(name=name, position=position, velocity=0.0, effort=None, positionUnit=unit,
                       velocityUnit=unit + '/s', effortUnit='unknown')
                  for name, position, unit in [('joint_3', 0.3, 'rad'), ('joint_1', 0.1, 'rad'), ('slide', 0.02, 'm')]]
        joint_state = dict(topic=self.config['jointTopic'], sourceTime=source_time, receivedUtc=now, joints=joints,
                           valid=True, reason='Synthetic joint state')
        tool_pose = dict(baseFrame=self.config['baseFrame'], toolFrame=self.config['toolFrame'], sourceTime=source_time, receivedUtc=now,
                         position=dict(x=0.3, y=0.02, z=0.15), rotation=dict(x=0, y=0, z=0, w=1),
                         valid=True, reason='Synthetic transform')
        return revision, joint_state, tool_pose

    def close(self):
        pass


def reject_constant(value):
    raise ValueError(f'Unsupported JSON constant {value}.')


async def read_frame(reader):
    header = await asyncio.wait_for(reader.readexactly(4), timeout=60)
    size = struct.unpack('!I', header)[0]
    if not 1 <= size <= MAX_FRAME:
        raise ValueError('Invalid length prefix.')
    body = await asyncio.wait_for(reader.readexactly(size), timeout=5)
    return json.loads(body.decode('utf-8'), parse_constant=reject_constant)


async def write_frame(writer, message):
    encoded = json.dumps(message, ensure_ascii=False, separators=(',', ':'), allow_nan=False).encode('utf-8')
    if not 1 <= len(encoded) <= MAX_FRAME:
        raise ValueError('Gateway response is outside its size budget.')
    writer.write(struct.pack('!I', len(encoded)) + encoded)
    await asyncio.wait_for(writer.drain(), timeout=3)


class Gateway:
    def __init__(self, provider, config, mode):
        self.gateway_id = str(uuid.uuid4())
        self.provider = provider
        self.config = config
        self.mode = mode
        self.clients = set()

    async def snapshot(self, session, after, wait_ms):
        deadline = time.monotonic() + wait_ms / 1000
        while True:
            revision, joint_state, tool_pose = self.provider.read()
            available = joint_state['valid'] and tool_pose['valid']
            expired = time.monotonic() >= deadline
            if (available and revision > after) or expired:
                return dict(gatewayId=self.gateway_id, sessionId=session, revision=revision, mode=self.mode,
                            available=available, waitExpired=wait_ms != 0 and expired and not (available and revision > after),
                            snapshotUtc=utc_now().isoformat(), jointState=joint_state, toolPose=tool_pose)
            await asyncio.sleep(min(0.05, max(0, deadline - time.monotonic())))

    async def serve_client(self, reader, writer):
        if len(self.clients) >= MAX_CLIENTS:
            writer.close()
            return
        self.clients.add(writer)
        session = None
        last_request = 0
        last_capture = None
        latest = None
        try:
            while True:
                request = await read_frame(reader)
                require_shape(request, ('version', 'id', 'sessionId', 'command', 'payload'))
                request_id = request['id']
                if not uint(request_id) or request_id <= last_request:
                    break
                last_request = request_id
                cmd, payload = request['command'], request['payload']
                if type(request['version']) is not int or request['version'] != VERSION:
                    await write_frame(writer, dict(version=VERSION, id=request_id, sessionId=session, ok=False,
                                                   code='wrong_version', message='Unsupported ROS 2 gateway protocol.'))
                    break
                try:
                    if cmd == 'hello' and session is None and request['sessionId'] is None:
                        if payload != dict(self.config, mode=self.mode):
                            raise RequestError('configuration_mismatch', 'The gateway mode, topic or frame configuration does not match.')
                        session = str(uuid.uuid4())
                        data = dict(self.config, gatewayId=self.gateway_id, sessionId=session, mode=self.mode)
                    elif session is None or request['sessionId'] != session:
                        raise RequestError('bad_session', 'An active gateway session is required.')
                    elif cmd == 'state':
                        require_shape(payload, ())
                        data = await self.snapshot(session, -1, 0)
                    elif cmd == 'wait':
                        require_shape(payload, ('afterRevision', 'waitMilliseconds'))
                        previous, wait_ms = payload['afterRevision'], payload['waitMilliseconds']
                        if type(previous) is not int or not -1 <= previous <= 9_223_372_036_854_775_807 or not uint(wait_ms) or wait_ms > 8000:
                            raise RequestError('bad_wait', 'The wait revision or deadline is invalid.')
                        data = await self.snapshot(session, previous, wait_ms)
                        data['waitExpired'] = not (data['available'] and data['revision'] > previous)
                    elif cmd == 'simulation.candidate' and self.mode == SIMULATION:
                        run, frame, last_capture, expires, now = validate_candidate(payload, self.config, last_capture)
                        data = dict(gatewayId=self.gateway_id, sessionId=session, candidateId=str(uuid.uuid4()), runId=run, frameId=frame,
                                    acceptedUtc=now.isoformat(), kind='pixel2d' if payload['pixel'] is not None else 'pose3d',
                                    destination='simulation-only')
                        # Keep at most one result, scoped to this socket. The simulator does not create a ROS publisher.
                        latest = (expires, dict(receipt=data, target=payload))
                    elif cmd == 'simulation.latest' and self.mode == SIMULATION:
                        require_shape(payload, ())
                        data = latest[1] if latest is not None and utc_now() < latest[0] else None
                    else:
                        raise RequestError('unsupported_command', 'This gateway does not expose that command.')
                    reply = dict(ok=True, data=data)
                except RequestError as error:
                    reply = dict(ok=False, code=error.code, message=str(error))
                await write_frame(writer, dict(reply, version=VERSION, id=request_id, sessionId=session))
        except (asyncio.IncompleteReadError, TimeoutError, ConnectionError, OSError, RequestError, ValueError, RecursionError):
            pass
        finally:
            self.clients.discard(writer)
            writer.close()
            try:
                await writer.wait_closed()
            except OSError:
                pass

    async def run(self, host, port):
        server = await asyncio.start_server(self.serve_client, host=host, port=port, backlog=MAX_CLIENTS, limit=MAX_FRAME)
        print(json.dumps(dict(mode=self.mode, version=VERSION, host=host, port=server.sockets[0].getsockname()[1])), flush=True)
        try:
            async with server:
                await server.serve_forever()
        finally:
            for writer in tuple(self.clients):
                writer.close()


def parse_arguments():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--simulation', action='store_true', help='Use only the built-in synthetic provider, without ROS.')
    parser.add_argument('--listen', default='127.0.0.1', help='Numeric loopback address.')
    parser.add_argument('--port', type=int, default=8765, help='TCP port. 0 requests an ephemeral test port.')
    parser.add_argument('--namespace', default='/')
    parser.add_argument('--joint-topic', default='joint_states')
    parser.add_argument('--base-frame', default='base_link')
    parser.add_argument('--tool-frame', default='tool0')
    parser.add_argument('--max-age-ms', type=int, default=1000, help='ROS reception freshness budget.')
    parser.add_argument('--joint-unit', action='append', default=[], help='Identify a joint position unit, e.g. lift=m or shoulder=rad.')
    args, ros_args = parser.parse_known_args()
    try:
        loopback = ipaddress.ip_address(args.listen).is_loopback
    except ValueError:
        loopback = False
    if not loopback or not 0 <= args.port <= 65535:
        parser.error('Use a numeric loopback address and port 0..65535.')
    if not (args.namespace == '/' or args.namespace.startswith('/') and valid_name(args.namespace, PATH)) or not valid_name(args.joint_topic, PATH):
        parser.error('Invalid ROS namespace or joint-state topic.')
    if not valid_name(args.base_frame, FRAME) or not valid_name(args.tool_frame, FRAME) or args.base_frame == args.tool_frame:
        parser.error('Base and tool frame identifiers must be valid and distinct.')
    if not 100 <= args.max_age_ms <= 10000:
        parser.error('Use a freshness budget from 100 to 10000 ms.')
    if ros_args and (args.simulation or ros_args[0] != '--ros-args'):
        parser.error('Additional ROS arguments are only allowed after --ros-args in read-only ROS 2 mode.')
    units = {}
    for pair in args.joint_unit:
        name, _, unit = pair.partition('=')
        if not name or len(name) > 128 or unit not in ('rad', 'm') or name in units or len(units) >= MAX_JOINTS:
            parser.error('Joint units must use unique <joint-name>=rad or <joint-name>=m values.')
        units[name] = unit
    topic = args.joint_topic if args.joint_topic.startswith('/') else args.namespace.rstrip('/') + '/' + args.joint_topic
    return args, ros_args, units, dict(namespace=args.namespace, jointTopic=topic, baseFrame=args.base_frame, toolFrame=args.tool_frame)


def main():
    args, ros_args, units, config = parse_arguments()
    if args.simulation:
        provider = SimulationProvider(config)
    else:
        from ros_provider import RosProvider
        try:
            provider = RosProvider(config, args.max_age_ms, units, ros_args)
        except ImportError as error:
            raise SystemExit(f'An existing ROS 2 Python environment with rclpy, sensor_msgs and tf2_ros is required: {error}') from None
    try:
        asyncio.run(Gateway(provider, config, SIMULATION if args.simulation else READ_ONLY).run(args.listen, args.port))
    except KeyboardInterrupt:
        pass
    finally:
        provider.close()


if __name__ == '__main__':
    main()
