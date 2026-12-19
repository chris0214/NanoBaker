# 构建和验收标准版

在仓库根目录执行。预览版使用 Windows x64，构建时无需安装 Unity 或 NVIDIA 开发包。Unity 测试需要单独安装编辑器。

## 构建

- PowerShell 7、Visual Studio 的 x64 C++ 桌面工具和 Windows SDK。生成安装器还需系统中的 .NET Framework 4.x 编译器。
- Rust MSVC 工具链，已用 Rust 1.92.0 构建。保持 Cargo.lock 锁定。
- 将 [Slang](https://github.com/shader-slang/slang/releases/tag/v2026.13.1) 的 bin 目录加入 PATH。测试使用 slangc 2026.13.1。首次编译会生成硬件光追和软件求交两组着色器。
- 首次构建需要访问 Rust 依赖源和 [OIDN 2.5.0 官方发行包](https://github.com/RenderKit/oidn/releases/tag/v2.5.0)。脚本会检查压缩包校验值，打包时再核查 14 个运行库和 4 份许可与声明。

```powershell
./Build.ps1 -Package
```

安装器、手动安装 ZIP 与 SHA-256 文件位于 `output/`。省略 `-Package` 时只准备本地插件目录 `unity/`。构建脚本不覆盖同名发行文件，重新打包可用 `-Destination` 选择新的输出位置。已有旧版 OIDN 时请在干净的源码副本构建，避免混入其他版本。

若已缓存所有 Rust 依赖和 OIDN 官方 ZIP，可离线执行以下命令。

```powershell
./Build.ps1 -Offline -OidnArchive ./target/oidn-2.5.0.zip -Package -Destination ./output/offline
```

## 测试

Rust 测试另需 CMake 和 Ninja。推荐在 x64 Visual Studio 开发者 PowerShell 7 中运行。带有窗口和 Vulkan 设备的测试应单独运行，避免多个测试同时使用同一个预览进程。

```powershell
$env:CMAKE_GENERATOR = 'Ninja'
cargo test --locked --release --lib
cargo test --locked --release --lib test_irradiance_stream -- --ignored
./tools/tests/Installer.ps1 -Setup ./output/NanoBaker-Setup-0.16.0-preview.9.exe
```

安装器测试在 `temp/` 新建空工程，覆盖锁定、升级、回退、卸载和用户资产保护。加 `-Previous` 指定可信的旧版安装器可测试跨版本升级。两个安装器旁均需有配套校验文件。

### Unity 预览与烘焙

只在全新测试工程运行。测试会创建并保存场景，重开场景后退出编辑器。

1. 创建 Unity 2022.3 BIRP 工程，选择线性色彩空间和 DX11，关闭 Unity 并安装标准版。
2. 把 `tools/tests/StandaloneCheck.cs` 放入测试工程 `Assets/Editor/`，在同目录创建 `GlimEditor.asmref`，内容为 `{"reference":"GUID:470c350bbee72b1d78db34c4d84a382a"}`。
3. 在工程根目录创建空文件 `.standalone-check`。将下面的环境变量指向 Unity.exe 和测试工程绝对路径。每次换一个新的英文字母和数字组成的测试名称。
4. 查看日志中的 `PLUGIN PASS`、生成的预览图片和 EXR 光照贴图。测试核对转动视角后旧结果失效、末次降噪、金属反射、不同显示模式以及重开后的贴图和材质。

```powershell
$env:NANO_CASE = 'Standard01'
$log = Join-Path $env:TEST_PROJECT "$env:NANO_CASE.log"
& $env:UNITY_EXE -batchmode -force-d3d11 -force-gfx-mt -projectPath $env:TEST_PROJECT -logFile $log -executeMethod StandaloneCheck.Run
```

## 发布前

公开构建时，先在仓库根目录的新 PowerShell 会话里设置路径映射，再运行上面的打包命令。这样可以减少 Rust 报错信息里留下的本机路径。

```powershell
$env:CARGO_ENCODED_RUSTFLAGS = "--remap-path-prefix=$env:USERPROFILE=/builder" + [char]31 +
    "--remap-path-prefix=$((Get-Location).Path)=/NanoBaker"
```

上传前检查最终 DLL 和安装包，确认未写入本机用户名、工作目录和密钥。参考 [Rust 路径映射说明](https://doc.rust-lang.org/rustc/remap-source-paths.html)。

保持标准版与可选扩展分开。升级 Rust、OIDN 或其依赖时同步复核 `tools/OIDN.csv`、`docs/RustDependencies.csv`、`unity/license/` 中的声明和第三方许可。正式发布前再测目标显卡、VRChat 世界构建和已有地图的升级恢复。
