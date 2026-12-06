# 发布与维护这个 fork

## 首次发布

1. **改更新检查的仓库地址**（重要）：`src/SF6Viewer.App/Ui/Updater.cs` 里的

   ```csharp
   private const string Repo = "Kikou1998/sf6-chara-viewer-enhanced";
   ```

   改成你自己的 `用户名/仓库名`，否则程序会去查原作者的 Releases，点「立即更新」会把你的版本换回官方版。

2. **编译**（需要 .NET 10 SDK）：

   ```powershell
   .\build-release.ps1
   # SDK 不在 PATH、或需要离线 NuGet 套件时：
   .\build-release.ps1 -Dotnet D:\dotnet10\dotnet.exe -Source D:\nugetpkgs
   ```

   输出 `release\SF6ModViewer-1.4.0-win-x64.zip`（约 47 MB）。

3. **推送**（仓库已经初始化、提交好，`origin` 也已指向
   `Kikou1998/sf6-chara-viewer-enhanced`；`http.sslBackend=openssl` 是本机代理环境下可用的设置）：

   ```powershell
   git -c http.sslBackend=openssl push -u origin main
   ```

   如果以后换了仓库，改地址：`git remote set-url origin https://github.com/USER/REPO.git`

4. **发 Release**：新建 tag `v1.4.0`，把 zip 传上去。或者一次做完：

   ```powershell
   $env:GITHUB_TOKEN = "ghp_xxx"
   python tools/publish-github.py --repo sf6-mod-viewer-autocam
   ```

## Release 约定（内置更新器依赖这些）

- 资源文件名必须以 **`-win-x64.zip`** 结尾，更新器只认这个后缀。
- zip 根目录含：`SF6ModViewer.exe`、`cimgui.dll`、`glfw3.dll`、`LICENSE.txt`、`README.txt`。
- tag 用 `vX.Y.Z`，与 `SF6Viewer.App.csproj` 的 `<Version>` 一致（现在是 1.4.0）。
- 每次发版先更新 `CHANGELOG.md`，Release notes 用 `--generate-notes` 或自己写。

## 自动构建

`.github/workflows/release.yml`：push 一个 `v*` tag 时，GitHub Actions 会自动编译、
打包并创建 Release（不需要任何人本地装 .NET）。手动运行 workflow 只产出 Artifact。

> 推 `.github/workflows/*` 需要 token 带 `workflow` 权限；没有的话先在网页上添加这个文件。

## 同步上游

```powershell
git remote add upstream https://github.com/maxhorng/sf6-mod-viewer.git
git fetch upstream
git rebase upstream/main      # 我们的改动少，rebase 历史最干净
```

冲突通常集中在 `ViewerApp.cs`、`Program.cs`、`Loc.cs`、`Updater.cs`。
同步后要重新编译并测试（见下），再升一个版本号发 Release。

## 每次同步后的自测

```powershell
# 相机是否还跟着角色 + 是否在转（不需要窗口）
SF6ModViewer.exe --camtest 28 1 etc/demo 4 400 false

# 渲染对比（可选）
$env:SF6_AUTOCAM = "180"
SF6ModViewer.exe --snapshot out.png 28 1 0 full 10 etc/demo 4 300
```

`--camtest` 正常时最后一行类似：
`follow error 0.1465  yaw turned 120.0deg  expected 120.0deg`。

## 许可

GPL-3.0：发布二进制时必须同时提供完整源码（这个仓库就是），保留 `LICENSE`、`NOTICE`
和原作者的版权声明，并在 `CHANGELOG.md` 里写明改了什么、什么时候改的。
