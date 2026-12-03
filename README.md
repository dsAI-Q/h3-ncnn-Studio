# 大圣Ai · h3-ncnn-Studio

把 [h3-ncnn-vulkan](https://github.com/nihui/h3-ncnn-vulkan)（MiniMax-H3 的 ncnn/Vulkan 版，纯 CLI）封装成 Windows 桌面工具。
三种工作流、全部命令行参数都能在界面上调，底层仍然调用原来的 `h3-ncnn-vulkan.exe`，不重写推理。

![主界面](screenshots/main.png)

## 新功能（0.2.4）

- **按时长输入**：h3 固定 24 fps，界面上的「帧数」改成「时长(秒)」—— 填秒数，工具自动 ×24
  换算成帧数（四舍五入），旁边实时显示 `= 56 帧 · 2.33 秒`。
  FL2VA 的「每段帧数」同步改成「每段时长(秒)」，逗号分隔，例如 `2.33, 2.5`。

## 新功能（0.2.2）

- **名片改版**：右侧并排两张二维码（QQ 群 / ComfyUI 招生），左侧联系方式与可点链接不变；
  生成时日志覆盖整块，跑完恢复。
- **猴子图标**：exe 与窗口图标换成 LocModel 下载器同款（内嵌 16–256 px 六档）。
- **MP4 输出**：格式下拉新增 `.mp4 转码`。h3 原生只写 `.webm`/`.mkv`，选 MP4 时先出临时 webm，
  跑完用 ffmpeg 转 H.264 + AAC，临时文件自动删除。
- **帧率提示**：「帧数」旁实时显示按 24 fps 折算的时长（h3 固定 24 fps，CLI 没有帧率参数）。

## 新功能（0.2.1）

- **名片放进日志框**：不生成时，日志框里直接显示大圣Ai的联系方式与二维码，链接蓝色可点、
  文字可选中复制；点「开始生成」后日志覆盖整块，跑完自动恢复名片。
- **修参数区遮挡**：标签改为按文字自适应宽度，`宽 × 高`、`帧数`、`模型目录`、`输出格式`
  等输入框不再被左边标签盖住，数值和路径都能完整显示。

## 新功能（0.2.0）

- **一键下载全套模型**：魔塔 `nihuisyzl/h3-ncnn`（46 个文件 / 191.9 GB）或 HF `nihui-szyl/h3-ncnn`（44 个 / 191.9 GB），
  aria2 多线程（-x16 -s16）、断点续传、已完整文件按大小跳过、下载前查磁盘空间；
  找不到 aria2c 会问你，确认后自动下载官方包并校验 SHA256。
- **底部品牌区**：LocModel 下载器那张名片（可点链接 + 二维码）放在日志框左侧，点「开始生成」后自动隐藏，日志占满整行。

## 三种模式

| 页签 | 命令行 | 用途 |
|---|---|---|
| 文生视频 T2VA | `-t t2va` | 一条提示词直接出带音频的视频 |
| 首尾帧 FL2VA | `-t fl2va` | 关键帧之间补动画；2 张＝首尾，多张＝中间关键帧，每段可给帧数和提示词 |
| 多模态参考 Ref2VA | `-t ref2va` | 参考图 + 参考视频/音频，提示词里用 `<Picture 1>`、`<Audio 1>` 指代 |

## 覆盖的全部参数

`-p -o -i -s -f -l -r -m -g -t`、`--last-image`、`--reference-video`、`--reference-audio`、
`--reference-short-edge`、`--reference-video-short-edge`、`--lora`（可多个）、`--lora-scale`、
`--bake-modulations`、`--rough-mode`、`--kv-cache-mib`、`--ram-budget`、`--vram-budget`、`--estimate-memory`。

界面上还有：实时日志（tail 运行日志）、进度条与已用时间、取消（结束整棵进程树）、预估显存（只算不跑）、
检测显存（读 nvidia-smi 自动给预算）、复制完整命令行、参数说明、任务历史 `data/history.jsonl`。

## 快速开始

1. 确认 `E:\h3-ncnn-vulkan\h3-ncnn-vulkan.exe` 与 `models\h3`（41 个文件 / 191.9 GB）就绪；
   换机器就在右上角「程序」里重选，模型目录一行会显示 `6/6 子目录（完整）`。
2. 选页签、填提示词；16 GB 显卡先用 `384×256 / 56 帧` 试跑。
3. 显存不够（`available VRAM fell below…`）时点「检测显存」，它会把预算调到「空闲 − 512」。

## 实测（RTX 5070 Ti 16 GB，全部由本 GUI 驱动）

| 模式 | 参数 | 耗时 | 产物 |
|---|---|---|---|
| T2VA | 384×256 / 56 帧 / 2 步 / vram 12288 | 283 秒 | VP9 + Opus，2.33 秒 |
| FL2VA | 2 张关键帧 / 56 帧 / 6 步 | 312 秒 | 同上 |
| Ref2VA | 1 张参考图（短边 512）/ 56 帧 / 6 步 | 307 秒 | 同上 |

加载权重占大头（conditioning ≈125 s、modulation bank ≈64 s、DiT load ≈95 s），采样本身 3 秒/步。

## 已知限制

- 一次只能跑一个任务（16 GB 卡并发会互相抢显存，程序会检测并拒绝）。
- 加载阶段可能几分钟没有新日志，状态行显示已用时间。
- 1920×1088 需要 26 GB 以上显存预算，16 GB 卡不要选。
- Ref2VA 的「图像短边」默认 512；2048 会要 16 GB 单缓冲，超过 Vulkan 4 GB 上限。
- 极少数情况下首次为某个步数烘焙调制缓存会报 `cannot create temporary modulation bank: Permission denied`：
  用界面上的「复制命令行」在 cmd 里跑一次同样参数（bank 会写进模型目录），之后 GUI 直接复用即可。
- 本工具不修改 `E:\h3-ncnn-vulkan` 里的程序与模型，只往 `output\` 写产物。

## 从源码构建

```bat
build.cmd
```

只需 .NET Framework 4.x 自带的 `csc.exe`，无第三方依赖。源码四个文件：
`H3Studio.cs`（核心与参数拼装）、`MainForm.cs`（界面）、`ModelDownloader.cs`（模型下载窗口）、`SelfTest.cs`（自检）。

```bat
h3-ncnn-Studio.exe --selftest              :: 内置回归测试（42 条）
h3-ncnn-Studio.exe --shot out.png          :: 界面截图（只画自己窗体）
h3-ncnn-Studio.exe --run --prompt "..." --steps 6 --vram 12288 --out out.webm
                                     :: 无人值守跑一条（与点「开始生成」同一条路径）
```

`--run` 还支持 `--mode t2va|fl2va|ref2va`、`--images "a.png;b.png"`、`--w/--h/--frames/--seed`、
`--auto-log <路径>`。

## 实现要点

- GUI 通过 `cmd.exe /c` 启动 h3 并把输出重定向到 `data\run-*.log`，再由 GUI tail：
  直接由窗口程序拉起 h3 时，某些环境下 h3 会写不了临时权重文件。
- 启动时把自身 CWD 固定到程序目录；给子进程显式设置 `TEMP`/`TMP`/`H3_WEIGHT_TMPDIR`。

## 更新记录

**0.2.5**
- 修「另存…」：输出框为空时，保存对话框没有文件名、`保存` 是灰的点不了
  —— 现在自动预填 `h3_模式_时间戳.webm`，过滤器加 mp4，选完自动同步输出格式
- 对话框会先确保输出目录存在（默认 `E:\h3-ncnn-vulkan\output`）

**0.2.4**
- 「帧数」输入框改为「时长(秒)」：h3 固定 24 fps，工具自动换算帧数（`SecondsToFrames`，四舍五入，最少 1 帧）
- FL2VA「每段帧数」改为「每段时长(秒)」，逗号分隔，`2.33, 2.5` → 56 / 60 帧
- 值旁边实时显示「= 56 帧 · 2.33 秒」；配置改存 `sec`，旧配置的 `frames` 自动折算
- 自检新增 5 条（秒↔帧、每段秒数列表），共 45 条

**0.2.3**
- 改名 **h3-ncnn-Studio**：exe、窗口标题、任务栏、用户代理全换，避免和 10 月那套
  `H3 Studio Open`（Electron + ComfyUI）混淆；功能不变

**0.2.2**
- 名片：删掉旧二维码，右侧并排 QQ 群 / ComfyUI 招生两张码（内嵌资源，单 exe 可用）
- 图标：exe + 窗口改用猴子图标（`/win32icon:icon.ico`，16/24/32/48/64/128/256）
- MP4：新增 `.mp4 转码`（h3 出 webm → ffmpeg 转 H.264+AAC），找不到 ffmpeg 会明确提示
- 「帧数」旁显示 24 fps 折算时长；`SelfTest` 增加 2 条 MP4 命令行用例（共 42 条）
- 修上一版名片在日志框底部被裁一行的问题（改用自然行距 + 8 pt）

**0.2.1**
- 品牌名片改为直接画在日志框里（RichTextBox + RTF 内嵌二维码），可复制、链接可点；
  生成时日志覆盖，跑完恢复
- 修参数区标签遮挡输入框：标签 AutoSize，`宽 × 高` / `帧数` / `模型目录` / `输出格式` 恢复完整显示
- 修自动模式（`--auto-log`）写日志时误把名片内容当成运行日志
- 内置二维码资源随 exe 编译（`/resource:brand_qr.png`），单 exe 也能显示

**0.2.0**
- 新增「下载全套模型」窗口：魔塔/HF 双源、aria2 多线程、断点续传、跳过已完成、磁盘检查、自动安装 aria2
- 底部日志框左侧加品牌名片（Links 可点、二维码），跑任务时自动隐藏
- 修 TLS：.NET 4 默认不启用 TLS 1.2，魔塔/HF 的 HTTPS 会直接失败
- 修重定向：hf-mirror 会回 308，.NET 4 不认，改为手动跟随

**0.1.0**
- 首版：三模式页签 + 全部 20 个参数 + 实时日志/进度/取消 + 预估显存 + 检测显存 + 复制命令行 + 自检 25 条
- 三种模式均已用本 GUI 实跑出片（见上表）

## 许可

- 本项目只是命令行前端；`h3-ncnn-vulkan` 代码 Apache-2.0，模型权重受 MiniMax H3 Community License。
- 本仓库不含模型文件。
