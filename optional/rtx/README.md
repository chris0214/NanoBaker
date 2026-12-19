# 可选预览接口

标准版可独立编译、预览和烘焙。这个目录只保存项目编写的两份接口源码、Unity 导入设置与本地编译脚本。使用外部开发包前，请单独获取并阅读相应条款。

- `GlimRR.cpp` 连接 NGX 的光线重建接口。
- `GlimScreenOIDN.cpp` 在 DX11 和 CUDA 之间传递预览贴图，使用 OIDN 的 CUDA 设备。
- 这两个接口都在编辑器使用。它们不会改变正式烘焙的贴图降噪算法。

## 本地开发

测试环境为 Windows x64、DX11、兼容的 RTX 显卡、CUDA Toolkit 12.8、[DLSS SDK 310.9.16](https://github.com/NVIDIA/DLSS/tree/9981c6350dc58c0ce21f024fd65e31e851c31689) 以及 OIDN 2.5.0 的完整 Windows 开发包。自行准备这些依赖，放在源码目录外。

在 x64 Visual Studio 开发者 PowerShell 7 中，将环境变量指向相应的根目录。项目 ID 使用你自己项目的 GUID。

```powershell
./optional/rtx/Build.ps1 -Sdk $env:DLSS_SDK -Cuda $env:CUDA_PATH -Oidn $env:OIDN_ROOT -ProjectId $env:NGX_PROJECT_ID
```

输出在 `target/rtx-local/`。脚本只编译本地接口，未生成可对外分发的增强版。调试时请使用单独的本地测试工程，在关闭 Unity 后将接口 DLL 与配套 meta 放入该工程嵌入包的 `Editor/`。光线重建还需要在该包的 `Editor/DLSS~/` 中按授权提供公开发行版的 `nvngx_dlssd.dll` 和对应许可。标准打包脚本会拒绝收录这些文件。

## 分发前检查

本仓库的 MIT 许可仅覆盖有权按该许可提供的代码。公开分发 NVIDIA 组件前，按所用版本的[主协议](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/LICENSE.txt#L383-L406)和[RTX 补充条款](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/LICENSE.txt#L445-L485)核实硬件范围、用户条款、产品内署名、商标样稿批准和适用的商业发布通知。另行核对 [CUDA 许可](https://docs.nvidia.com/cuda/archive/12.8.0/eula/index.html)。不要把下载的 SDK、头文件或编译产物提交到源码仓库。
