<h1 align="center">NanoBaker</h1>

<p align="center">
  为 Unity 内置渲染管线与 VRChat 世界制作的光照烘焙工具<br>
  <strong>Windows x64 · Unity 2022.3 · BIRP · 中文面板</strong>
</p>

<p align="center">
  <a href="https://github.com/chris0214/NanoBaker/releases/download/v0.16.0-preview.9/NanoBaker-Setup-0.16.0-preview.9.exe"><strong>下载安装器</strong></a>　·　
  <a href="https://github.com/chris0214/NanoBaker/releases/tag/v0.16.0-preview.9">预览版说明与 ZIP</a>　·　
  <a href="unity/README.md">使用手册</a>　·　
  <a href="docs/Build.md">从源码构建</a>
</p>

在场景里拖动灯光、调整材质，直接看间接光、阴影和金属反射。满意后再烘焙光照贴图与反射探针，还可以单独导出环境光遮蔽（AO）贴图。

| 原始累积 · 32 次采样 | OIDN 后台降噪 · 同一视角 |
| :---: | :---: |
| ![原始预览，蓝墙与地面阴影可见颗粒](docs/preview-raw.png) | ![降噪预览，墙面和阴影更平滑](docs/preview-oidn.png) |

## 开始试灯

1. 关闭目标 Unity 工程，运行安装器，选择包含 `Assets` 和 `Packages` 的工程目录。
2. 打开工程，选择 **工具 → NanoBaker → 预览与烘焙**，开启原材质预览。
3. 拖动灯光，停下后等待画面收敛。确认参与烘焙的物体和贴图组，再开始烘焙。

**运行环境**　使用线性色彩空间和 DX11 编辑器。显卡驱动需支持 Vulkan。标准版内置 Glim 和 OIDN，预览由显卡追踪光线、CPU 降噪。VRC Light Volumes 按需另装。

**从 Glim 升级**　沿用原包 ID 和组件引用，同一工程只保留一份。安装器会将旧嵌入包备份到 `GlimBackups/Packages`。[查看升级、回退与卸载步骤](unity/README.md#安装覆盖升级和卸载)

---

© 2026 克里斯提亚娜/椰果柠檬冰茶 · [MIT](LICENSE) · 基于 [z3y / Glim](https://github.com/z3y/glim) 开发，保留[原作许可](unity/license/MIT.txt)。

[第三方声明](unity/license/README.md) · [依赖清单](docs/RustDependencies.csv) · [可选 RTX 接口](optional/rtx/README.md)（标准版不含 DLSS 或 NGX）
