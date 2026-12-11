# ROS 2 simulation-only vision candidate

Start `python tools/ros2_gateway/gateway.py --simulation` from the repository or release root. The local simulator listens at `127.0.0.1:8765`. Open the example in VisionForge and explicitly run the flow. The flow reads synthetic JointState and TF, waits for an updated state, and sends the detected Blob bounding center as a pixel candidate. The receipt says `simulation-only`; it does not represent a robot command. The source image is a generated 64×48 grayscale PNG. Stop the gateway with Ctrl+C.
