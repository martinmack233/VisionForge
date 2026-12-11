"""Verify the simulator over real loopback TCP and optionally run the shipped project."""

import argparse
import json
import os
import queue
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path


class Client:
    def __init__(self, port):
        self.sock = socket.create_connection(('127.0.0.1', port), timeout=5)
        self.stream = self.sock.makefile('rb')
        self.request_id = 0
        self.session = None

    def __enter__(self):
        return self

    def __exit__(self, *unused):
        self.stream.close()
        self.sock.close()

    def request(self, command, payload, *, ok=True, session=None, version=1):
        self.request_id += 1
        data = json.dumps(dict(version=version, id=self.request_id, sessionId=self.session if session is None else session,
                               command=command, payload=payload)).encode('utf-8')
        wire = struct.pack('!I', len(data)) + data
        # Split the length prefix and payload to exercise TCP message framing.
        self.sock.sendall(wire[:2])
        self.sock.sendall(wire[2:9])
        self.sock.sendall(wire[9:])
        size = struct.unpack('!I', self.stream.read(4))[0]
        assert 0 < size <= 65536
        reply = json.loads(self.stream.read(size))
        assert reply['id'] == self.request_id and reply['ok'] == ok
        return reply['data'] if ok else reply['code']

    def hello(self, mode='simulation', **arguments):
        config = dict(mode=mode, namespace='/', jointTopic='/joint_states', baseFrame='base_link', toolFrame='tool0')
        hello = self.request('hello', config, **arguments)
        if isinstance(hello, dict):
            assert hello['mode'] == mode
            self.session = hello['sessionId']
        return hello


def verify_protocol(port):
    with Client(port) as client:
        assert client.hello('ros2-readonly', ok=False) == 'configuration_mismatch'
        hello = client.hello()
        snapshot = client.request('state', {})
        assert snapshot['sessionId'] == hello['sessionId'] and snapshot['available']
        axes = {joint['name']: joint for joint in snapshot['jointState']['joints']}
        assert axes['joint_1']['positionUnit'] == 'rad' and axes['slide']['positionUnit'] == 'm'
        assert snapshot['toolPose']['rotation']['w'] == 1
        updated = client.request('wait', dict(afterRevision=snapshot['revision'], waitMilliseconds=1000))
        assert not updated['waitExpired'] and updated['revision'] > snapshot['revision']
        no_update = client.request('wait', dict(afterRevision=2**60, waitMilliseconds=70))
        assert no_update['waitExpired']
        assert client.request('state', {}, ok=False, session=str(uuid.uuid4())) == 'bad_session'
        assert client.request('motion.execute', {}, ok=False) == 'unsupported_command'
        now = datetime.now(timezone.utc)
        target = dict(runId=str(uuid.uuid4()), source=dict(frameId=str(uuid.uuid4()), coordinateSpace='image',
                      originX=0, originY=0, width=64, height=48, capturedUtc=now.isoformat()),
                      expiresUtc=(now + timedelta(seconds=3)).isoformat(),
                      pixel=dict(coordinateSpace='image', x=33, y=24), pose=None)
        receipt = client.request('simulation.candidate', target)
        assert receipt['destination'] == 'simulation-only' and receipt['kind'] == 'pixel2d'
        assert receipt['frameId'] == target['source']['frameId'] and receipt['sessionId'] == client.session
        assert client.request('simulation.latest', {})['target']['pixel'] == target['pixel']
        older = dict(target, source=dict(target['source'], capturedUtc=(now - timedelta(milliseconds=200)).isoformat()))
        assert client.request('simulation.candidate', older, ok=False) == 'stale_frame'
        out_of_bounds = dict(target, pixel=dict(target['pixel'], x=64))
        assert client.request('simulation.candidate', out_of_bounds, ok=False) == 'bad_target'
        wrong_frame = dict(target, pixel=None, pose=dict(baseFrame='base_link', toolFrame='other', position=dict(x=0, y=0, z=1),
                                                       rotation=dict(x=0, y=0, z=0, w=1)))
        assert client.request('simulation.candidate', wrong_frame, ok=False) == 'frame_mismatch'
        metric = dict(wrong_frame, pose=dict(wrong_frame['pose'], toolFrame='tool0'))
        assert client.request('simulation.candidate', metric)['kind'] == 'pose3d'
    with Client(port) as client:
        assert client.hello()['sessionId'] != hello['sessionId']
        assert client.request('simulation.latest', {}) is None
    with Client(port) as client:
        assert client.hello(ok=False, version=2) == 'wrong_version'


def execute_projects(example, port, console, host):
    with tempfile.TemporaryDirectory(prefix='visionforge-ros2-verify-') as tmp:
        project = Path(tmp) / 'project.json'
        content = json.loads((example / 'project.json').read_text(encoding='utf-8'))
        for node in content['Nodes']:
            if 'Gateway' in node['Parameters']:
                node['Parameters']['Gateway']['Port'] = port
        project.write_text(json.dumps(content), encoding='utf-8')
        shutil.copyfile(example / 'target.png', Path(tmp) / 'target.png')
        for app, command in ((console, ['run', str(project)]), (host, ['--project', str(project), '--once'])):
            if app is None:
                continue
            completed = subprocess.run([str(app.resolve()), *command], capture_output=True, text=True,
                                       encoding='utf-8', timeout=45, env=dict(os.environ, DOTNET_CLI_UI_LANGUAGE='en'))
            print(completed.stdout, end='')
            if completed.stderr:
                print(completed.stderr, file=sys.stderr, end='')
            assert completed.returncode == 0, f'{app.name} exited with {completed.returncode}'
            assert 'simulation-only' in completed.stdout or app == host, 'The Console did not display a simulator receipt.'
            print(f'{app.name}: supplied example executed successfully')


def read_startup(process, results):
    results.put(process.stdout.readline())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--console', type=Path)
    parser.add_argument('--host', type=Path)
    parser.add_argument('--example', type=Path, default=Path(__file__).resolve().parents[2] / 'Examples' / 'ros2-simulation')
    args = parser.parse_args()
    script = Path(__file__).with_name('gateway.py')
    process = subprocess.Popen([sys.executable, str(script), '--simulation', '--port', '0'], stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, encoding='utf-8', creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
    try:
        results = queue.Queue(maxsize=1)
        threading.Thread(target=read_startup, args=(process, results), daemon=True).start()
        info = json.loads(results.get(timeout=10))
        assert info['mode'] == 'simulation' and info['version'] == 1
        verify_protocol(info['port'])
        print('Simulator protocol: version, split framing, named joints, TF, waiting, candidate, invalid input, and reconnect checks passed')
        execute_projects(args.example, info['port'], args.console, args.host)
    finally:
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=5)
        if process.stderr:
            errors = process.stderr.read()
            if errors:
                print(errors, file=sys.stderr, end='')


if __name__ == '__main__':
    main()
