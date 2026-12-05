# 第三方组件说明

本仓库（h3-ncnn-Studio 的界面源码）以 MIT 许可发布，见 [LICENSE](LICENSE)。
下面这些组件**不是**本项目的衍生作品，本项目只是运行时调用它们，各自的许可独立生效。

## h3-ncnn-vulkan

- 仓库：<https://github.com/nihui/h3-ncnn-vulkan>
- 作用：真正的推理后端，本工具只负责拼命令行、跑进程、收日志。
- 本项目**不包含、不修改**它的源码和二进制，也不分发模型权重。
- 使用者需要自行获取：程序 `h3-ncnn-vulkan.exe` + `models\h3\` 模型（约 191.9 GB）。
- **模型权重的使用受 MiniMax H3 Community License 约束**，与本项目的 MIT 许可无关；
  商用、再分发前请自行阅读模型许可条款。

## aria2c

- 官网：<https://aria2.github.io/>
- 作用：一键下载模型时做多线程下载。
- 便携包里附带的 `aria2c.exe` 单独以 **GPLv2** 分发，许可证原文在包内 `LICENSE-aria2.txt`。
- 它是独立的可执行程序，不由本项目链接或修改；不需要下载功能时可以整个删掉。

## ffmpeg

- 官网：<https://ffmpeg.org/>
- 作用：MP4 输出时把 h3 生成的 webm 转成 H.264 + AAC。
- 本项目**不附带** ffmpeg，需要用户自己装并加进 PATH；不装只能用 webm/mkv。

## 图标

- 猴子图标来自作者自己的 LocModel 模型下载器（同作者作品），随本项目一并提供。
