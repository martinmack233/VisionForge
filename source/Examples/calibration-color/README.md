# 24 色校准与线性 sRGB CCM

复制后直接运行已知 CCM。也可在颜色校准页打开 chart.png 和 reference-fit.json，按顺时针标定四角并查看 24 个采样结果。

四角原图像素使用约 (1,1)、(598,1)、(598,398)、(1,398)，采样框 24 px。所有图片及参考值均为原始合成资源（CC0），没有复制实体色卡参考值。reference-independent.json 与 chart-independent.png 是独立验证，不参与拟合。工程资源 calibration.ccm.json 为用于验证校正方向的已知变换。
