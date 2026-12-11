# 面阵标定与点图去畸变

棋盘为 9×6 个内角点，实际有 10×7 个方格，每格 10 mm。views 中 9 张合成原图均为 960×720 Mono8。本项目创建的示例图由 generate_views.py 生成。

- 在面阵标定窗口选择 **载入合成示例 → 检测棋盘格 → 计算标定**。检查重投影 RMS、样本覆盖，以及校正前后的图像和角点。
- 在方案示例选择本工程并运行。LoadCameraCalibration 验证拟合资源 camera.json 的 SHA-256。UndistortImage 输出独立图像及坐标空间。UndistortPoints 使用同一个 Geometry 校正检测到的 54 个角点。
- 重新标定时，可将新资源保存到工程副本，选择该文件并核对、更新对应的 SHA-256。内置文件属于只读示例。
