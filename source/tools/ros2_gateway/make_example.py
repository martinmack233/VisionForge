"""Create a deterministic synthetic ROS 2 simulation-only project in a new folder."""

import argparse
import hashlib
import json
import struct
import zlib
from pathlib import Path


def chunk(kind, data):
    return struct.pack('!I', len(data)) + kind + data + struct.pack('!I', zlib.crc32(kind + data))


def png():
    width, height = 64, 48
    rows = [b'\0' + bytes(245 if 27 <= x < 39 and 19 <= y < 29 else 15 for x in range(width)) for y in range(height)]
    metadata = struct.pack('!IIBBBBB', width, height, 8, 0, 0, 0, 0)
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', metadata) + chunk(b'IDAT', zlib.compress(b''.join(rows))) + chunk(b'IEND', b'')


def node(id, kind, parameters):
    return dict(NodeId=id, NodeTypeId=kind, Name=kind, Parameters=parameters, PluginVersion='1.0.0', IsEnabled=True)


def link(src, output, target, input_port):
    return dict(SourceNodeId=src, SourcePort=output, TargetNodeId=target, TargetPort=input_port)


def check(node_id, port, expected, property_path=''):
    return dict(NodeId=node_id, Port=port, Expected=expected, Tolerance=0, Property=property_path)


def create(directory):
    directory.mkdir(parents=True, exist_ok=False)
    gateway = dict(Host='127.0.0.1', Port=8765, Namespace='/', JointTopic='joint_states',
                   BaseFrame='base_link', ToolFrame='tool0', TimeoutMilliseconds=3000, Simulation=True)
    session = dict(SessionName='simulator', Gateway=gateway)
    project = dict(SchemaVersion=3, ProjectId='81d31d06-5517-465f-8cc0-4f2e6577231a', ProjectName='ROS 2 simulation-only vision candidate',
                   Nodes=[node('image', 'ImageInput', dict(Path='target.png', PixelFormat='Mono8')),
                          node('blobs', 'BlobDetection', dict(Threshold=180, MinArea=1)),
                          node('items', 'CollectionAdapter', dict(MaximumItems=8)), node('select', 'CollectionSelect', dict(Index=0)),
                          node('read', 'Ros2ReadState', session), node('wait', 'Ros2WaitState', dict(session, WaitMilliseconds=1000)),
                          node('publish', 'Ros2SimulationCandidate', dict(session, PublishSimulationTarget=True, ValidMilliseconds=10000)),
                          node('close', 'Ros2Disconnect', dict(SessionName='simulator'))],
                   Connections=[link('image', 'Image', 'blobs', 'Image'), link('image', 'Image', 'items', 'Image'),
                                link('blobs', 'BlobResults', 'items', 'Blobs'), link('items', 'Collection', 'select', 'Collection'),
                                link('select', 'Item', 'publish', 'TargetItem'), link('image', 'Image', 'publish', 'Image'),
                                link('read', 'State', 'wait', 'PreviousState'), link('wait', '$done', 'publish', '$exec'),
                                link('publish', '$done', 'close', '$exec')], ROI=[], TemplateResources=[], AlgorithmVersion={})
    output = directory / 'project.json'
    output.write_text(json.dumps(project, indent=2) + '\n', encoding='utf-8', newline='\n')
    (directory / 'target.png').write_bytes(png())
    guide = ('# ROS 2 simulation-only vision candidate\n\n'
             'Start `python tools/ros2_gateway/gateway.py --simulation` from the repository or release root. '
             'The local simulator listens at `127.0.0.1:8765`. Open the example in VisionForge and explicitly run the flow. '
             'The flow reads synthetic JointState and TF, waits for an updated state, and sends the detected Blob bounding center '
             'as a pixel candidate. The receipt says `simulation-only`; it does not represent a robot command. '
             'The source image is a generated 64×48 grayscale PNG. Stop the gateway with Ctrl+C.\n')
    (directory / 'README.md').write_text(guide, encoding='utf-8', newline='\n')
    manifest = dict(SchemaVersion=1, Id='ros2-simulation', Name='ROS 2 模拟 · 视觉候选目标', Category='ROS 2 机器人',
                    Description='读取模拟关节和工具位姿，检测合成目标，并取得仅模拟候选回执。', Difficulty='基础', Tags=['ROS 2', 'Simulation'],
                    Project='project.json', Preview='target.png', Instructions='先启动本地模拟网关，再复制和显式运行工程。详见 README.md。',
                    Flow='关节状态和TF → 等待新状态 → 提交选中视觉候选 → 关闭会话',
                    LearningGoals='像素候选绑定当前帧，和三维机器人位姿分开。', TryIt='停止模拟网关并重新运行，检查断线结果。',
                    ExpectedSummary='收到 simulation-only 范围内的 pixel2d 候选回执。', Verification='回执通过实际回环协议产生。',
                    ExternalDependencies=['可选独立 Python 3.10+；先运行 gateway.py --simulation，无需 ROS 2 或设备。'],
                    RequiresExplicitCommunication=False, Expected=[check('blobs', 'BlobCount', 1), check('read', 'Available', True),
                        check('wait', 'Available', True), check('publish', 'Accepted', True), check('publish', 'Receipt', 'simulation-only', 'Destination'),
                        check('close', 'Closed', True)],
                    CommunicationExpected=[], Cases=[], Files={name: hashlib.sha256((directory / name).read_bytes()).hexdigest() for name in ('project.json', 'target.png', 'README.md')})
    (directory / 'manifest.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8', newline='\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path)
    create(parser.parse_args().output)
