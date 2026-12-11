"""ROS 2 adapter. Only JointState and TF data are consumed."""

import math
import threading
import time
from datetime import datetime, timezone


MAX_JOINTS = 128


def header_time(msg):
    stamp = msg.header.stamp
    return dict(seconds=stamp.sec, nanoseconds=stamp.nanosec, clock='ros')


class RosProvider:
    def __init__(self, config, max_age_ms, joint_units, ros_args):
        import rclpy
        from rclpy.executors import ExternalShutdownException, SingleThreadedExecutor
        from rclpy.qos import qos_profile_sensor_data
        from rclpy.signals import SignalHandlerOptions
        from rclpy.time import Time
        from sensor_msgs.msg import JointState
        from tf2_ros import Buffer, TransformException, TransformListener

        self.config = config
        self.max_age = max_age_ms / 1000
        self.joint_units = joint_units
        self._time = Time
        self._tf_error = TransformException
        self._rclpy = rclpy
        self._lock = threading.Lock()
        self._revision = 0
        self._joint = None
        self._pose = None
        self._joint_stamp = None
        self._pose_stamp = None
        self._joint_error = 'Waiting for a valid JointState sample.'
        self._pose_error = 'Waiting for a valid TF sample.'
        self._fault = False

        rclpy.init(args=ros_args, signal_handler_options=SignalHandlerOptions.NO)
        self.executor = SingleThreadedExecutor()
        self.node = None
        try:
            self.node = rclpy.create_node('visionforge_read_only_gateway', namespace=config['namespace'],
                                          start_parameter_services=False, enable_rosout=False)
            self.buffer = Buffer(node=self.node)
            self.listener = TransformListener(self.buffer, self.node)
            self.joint_subscription = self.node.create_subscription(JointState, config['jointTopic'],
                                                                    self.read_joint_message, qos_profile_sensor_data)
            self.timer = self.node.create_timer(0.05, self.read_pose)
            self.executor.add_node(self.node)
        except BaseException:
            self.executor.shutdown()
            if self.node is not None:
                self.node.destroy_node()
            rclpy.try_shutdown()
            raise

        def spin():
            try:
                self.executor.spin()
            except ExternalShutdownException:
                pass
            finally:
                with self._lock:
                    self._fault = True
                    self._revision += 1

        self.thread = threading.Thread(target=spin, name='visionforge-ros2-readonly', daemon=True)
        self.thread.start()

    def read_joint_message(self, msg):
        names = list(msg.name)
        arrays = (msg.position, msg.velocity, msg.effort)
        valid = (0 < len(names) <= MAX_JOINTS and len(names) == len(set(names)) and
                 all(name and len(name) <= 128 for name in names) and any(len(values) for values in arrays) and
                 all(len(values) in (0, len(names)) and all(math.isfinite(value) for value in values) for values in arrays))
        stamp = header_time(msg)
        stamp_key = stamp['seconds'], stamp['nanoseconds']
        now = datetime.now(timezone.utc).isoformat()
        if not valid or stamp_key == (0, 0):
            with self._lock:
                self._joint = None
                self._joint_error = 'JointState arrays, names or source timestamp are invalid.'
                self._revision += 1
            return
        joints = []
        for i, name in enumerate(names):
            unit = self.joint_units.get(name, 'unknown')
            pos, speed, effort = (values[i] if len(values) else None for values in arrays)
            joints.append(dict(name=name, position=pos, velocity=speed, effort=effort, positionUnit=unit,
                               velocityUnit=unit + '/s' if unit != 'unknown' else unit,
                               effortUnit={'rad': 'N·m', 'm': 'N'}.get(unit, unit)))
        with self._lock:
            if self._joint_stamp is not None and stamp_key <= self._joint_stamp:
                return
            self._joint_stamp = stamp_key
            self._joint = (time.monotonic(), dict(topic=self.config['jointTopic'], sourceTime=stamp, receivedUtc=now, joints=joints))
            self._revision += 1

    def read_pose(self):
        base, tool = self.config['baseFrame'], self.config['toolFrame']
        try:
            message = self.buffer.lookup_transform(base, tool, self._time())
        except self._tf_error:
            with self._lock:
                if self._pose is not None:
                    self._pose = None
                    self._revision += 1
                self._pose_error = 'The configured base-to-tool TF transform is unavailable.'
            return
        position, rotation = message.transform.translation, message.transform.rotation
        stamp = header_time(message)
        stamp_key = stamp['seconds'], stamp['nanoseconds']
        q = rotation.x, rotation.y, rotation.z, rotation.w
        if not all(math.isfinite(value) for value in (position.x, position.y, position.z, *q)) or abs(sum(x * x for x in q) - 1) > 1e-4:
            with self._lock:
                self._pose = None
                self._pose_error = 'TF contains invalid coordinates or a non-unit quaternion.'
                self._revision += 1
            return
        with self._lock:
            if self._pose_stamp is not None and stamp_key <= self._pose_stamp:
                return
            self._pose_stamp = stamp_key
            self._pose = (time.monotonic(), dict(baseFrame=base, toolFrame=tool, sourceTime=stamp,
                           receivedUtc=datetime.now(timezone.utc).isoformat(), position=dict(x=position.x, y=position.y, z=position.z),
                           rotation=dict(x=rotation.x, y=rotation.y, z=rotation.z, w=rotation.w)))
            self._revision += 1

    def read(self):
        with self._lock:
            now = time.monotonic()
            if self._joint is None:
                joints = dict(topic=self.config['jointTopic'], sourceTime=None, receivedUtc=None, joints=[], valid=False, reason=self._joint_error)
            else:
                received, content = self._joint
                valid = not self._fault and now - received <= self.max_age
                joints = dict(content, valid=valid, reason='JointState available.' if valid else 'JointState is stale or ROS 2 has stopped.')
            if self._pose is None:
                pose = dict(baseFrame=self.config['baseFrame'], toolFrame=self.config['toolFrame'], sourceTime=None, receivedUtc=None,
                            position=None, rotation=None, valid=False, reason=self._pose_error)
            else:
                received, content = self._pose
                source = content['sourceTime']
                dynamic = bool(source['seconds'] or source['nanoseconds'])
                valid = dynamic and not self._fault and now - received <= self.max_age
                reason = ('TF available.' if valid else 'TF is stale or ROS 2 has stopped.' if dynamic else
                          'TF has no dynamic source timestamp. Pose shown for inspection only.')
                pose = dict(content, valid=valid, reason=reason)
            return self._revision, joints, pose

    def close(self):
        self.executor.shutdown(timeout_sec=2.0)
        self.thread.join(timeout=3.0)
        self.listener.unregister()
        self.executor.remove_node(self.node)
        self.node.destroy_node()
        self._rclpy.try_shutdown()
