# AGENTS.md

本文件记录本仓库的**强制约定**。任何自动化代理或人工贡献者在改动代码前都应先读这里。

---

## 版本管理

### 版本号来源

唯一来源是 `build/version.json`，构建系统据此生成程序集版本：

```json
{
  "major": 0, "minor": 1, "patch": 3,
  "stage": "dev", "stageNumber": 5
}
```

- `stage` 取值：`dev` | `beta` | `preview` | `rc` | `release`
- `stageNumber` 只在同一阶段内递增，`release` 阶段忽略
- 版本字符串形如 `0.1.3-beta.4`，程序集显示为 `0.1.3-beta.4+<commit>`

### 阶段与分发

| stage | 用途 | 发布 GitHub | 打 Release 标签 |
|---|---|---|---|
| `dev` | 内部开发，可能有明显缺陷 | 否 | — |
| `beta` | 内测，可分享给测试人员 | 否 | 见下方规则 |
| `preview` | 公测 | 是 | 见下方规则 |
| `rc` | 正式版前最后验证 | 是 | 见下方规则 |
| `release` | 正式版 | 是 | 是 |

**大版本 0 期间只产出 `dev` 与 `beta`**，不会出现 `preview` / `rc` / `release`。

**在第一个`preview`版本更新之前**才将`beta`版发布 Github，出现之后**再也不发`beta`版**。

### Release 标签规则（重要）

**在 1.0.0 正式版发布之前：**

1. 打上 `preRelease` 标签的是**历史版本**，让它们不被高亮。
2. **只有最新那一个** Release 不带 `preRelease`，从而成为 GitHub 的 Latest。
3. 目标是：用户打开 Releases 页面，高亮的只有当前最新版。

发布新版本时的操作：

```powershell
# 新版本：不加 prerelease，自动成为 Latest
gh release create v0.1.3-beta.5 dist\*.msi dist\*.zip --title "0.1.3-beta.5" --notes-file notes.md

# 同时给上一个版本补上 prerelease 标记
gh release edit v0.1.3-beta.4 --prerelease
```

**1.0.0 正式版发布后：**

- 此规则**停用**。之后所有版本按正常语义化规则处理：
  正式版不带 `prerelease`，预发布版带。
- 同时删除 1.0.0 之前的所有 Release，不保留 beta 历史。

> 自动更新依赖这条规则：`releases/latest` 会直接返回唯一不带 prerelease 的那个版本。

### 版本号递增

- 修 bug 或小改动：`stageNumber` +1
- 一个版本内改动很多但仍在同一阶段：仍然只 +1（不要按提交数递增）
- 进入下一阶段：改 `stage`，`stageNumber` 重置为 1

---

## 构建

### 日常构建（不打包）

```powershell
dotnet build src\LLCL.App\LLCL.App.csproj -c Release -p:Platform=x64
```

**必须带 `-c Release`**。不带会编译到 Debug，产物路径不同，容易误以为改动没生效。

### 打包（MSI + 便携版）

```powershell
pwsh -ExecutionPolicy Bypass -File build\publish.ps1
```

产物在 `dist\`。脚本内部会：

1. 临时把 `stage` 强制为 `dev` 编译进 `bin`，保证 bin 目录永远是 dev 版本
2. 用真实 stage 发布到 `artifacts\publish-<rid>`
3. 生成 MSI，`ProductVersion` 编码阶段与序号

### MSI 版本号

格式 `major.minor.patch.<stageBase + stageNumber>`：

| stage | stageBase |
|---|---|
| dev | 0 |
| beta | 100 |
| preview | 200 |
| rc | 300 |
| release | **900（固定）** |

**正式版必须也用四段。** Windows Installer 逐段比较版本号，缺失段按 0 处理：
若正式版输出三段 `1.0.0`，会被当成 `1.0.0.0`，反而比同版本的 beta
（`1.0.0.101`）更旧——装过 beta 的用户将永远升不上正式版。
所以 release 固定取 900，高于所有预发布编码（rc 最大 399）。

**比较是逐段的，不是整体字符串。** `1.0.0.101` 比 `0.1.3.106` 新，
因为第一段 `1 > 0`，第四段不参与比较。跨大版本升级不需要重置段位。

**同 `FileVersion` 的 MSI 不会替换已安装文件**（退出码 0 但文件不变）。
发布前必须确认新版本的第四段大于用户已装版本，否则用户「装了但没变化」。
遇到这种情况只能让用户先卸载，或提升版本号重新发布。

### Forge 安装器外壳

`src/LLCL.Core/Assets/forge-shim.jar` 是预编译产物，源码在 `build/forge-shim/src`。
改动 Java 源码后重新生成：

```powershell
pwsh -ExecutionPolicy Bypass -File build\build-forge-shim.ps1
```

生成的 jar 需要提交进仓库，这样构建不依赖本机是否装了 JDK。

**必须用 `--release 8` 编译**：启动器可能用 Java 8 运行安装器，高版本字节码会直接抛
`UnsupportedClassVersionError`，界面上只显示一个无信息量的错误框。

---

## 代码约定

### 线程

- 界面更新一律通过 `DispatcherQueue.TryEnqueue`
- **不要在 UI 线程做文件遍历或网络请求**：目录统计、令牌刷新这类操作会明显卡住窗口
- 不要用 `.Result` / `.Wait()` 同步等待异步任务；端口探测这类超时分支尤其危险，
  未观察的任务异常会在终结器线程重抛并弹崩溃框

### 进度回调约定

`IProgress<(string step, double ratio)>` 的 `ratio`：

- `0..1`：正常进度
- **`-1`：该阶段无可量化进度**，界面应显示滚动条。用于运行安装器等长时间无反馈的步骤

### 错误处理

- 用户主动取消**不是错误**，不要抛异常也不要显示「失败」
- 背景任务（翻译、更新检查）失败只记日志，不影响主流程
- 面向用户的错误信息要说清「怎么办」，不要直接抛堆栈

### 数据与版权

- 模组中文名数据（`Assets/mcmod.buf`）沿用自 PCL，原始内容整理自 mcmod.cn
- 中文简介来自 `mod.mcimirror.top`
- 下载数据来自 Modrinth 与 CurseForge
- 版权归各来源所有。**关于页必须保留「数据来源」说明**，不得删除

---

## 测试

### 现有测试

`tests\LLCL.Core.Tests` 使用 xUnit，覆盖不依赖网络与磁盘状态的纯逻辑：

- 版本号解析与比较（`UpdateService.IsNewer`）
- 房间码生成、解析、校验位
- 诊断包的敏感信息脱敏（`DiagnosticsExporter.Redact`）
- 路径安全（整合包解压的越界校验）

运行：

```powershell
dotnet test tests\LLCL.Core.Tests\LLCL.Core.Tests.csproj -c Release
```

### 写测试的边界

值得测：纯函数、状态机、解析器、正则脱敏。
不值得测（也不该 mock 一整天）：WinUI 界面、真实网络请求、EasyTier 内核行为。

### CI

`.github/workflows/ci.yml` 在每次 push 与 PR 时：

1. `dotnet build -c Release`
2. `dotnet test`

CI 只验证编译与测试，不产出安装包（打包需要 Windows runner 且耗时较长，由人工触发）。

---

## 提交与发布

### 提交信息

用中文描述「做了什么、为什么」，不要写「update」「fix bug」这类无信息量的内容。
一次提交只做一件事。

### 发布前检查

1. `build/version.json` 的 stage / stageNumber 正确
2. `dotnet build -c Release` 通过
3. 启动一次，确认无崩溃、无报错日志
4. 打包并安装，确认 `ProductVersion` 的 commit 哈希是当前 HEAD
5. 按「Release 标签规则」处理 prerelease 标记

### 不要做的事

- 不要把 `pcl/`、`pclce/` 提交进仓库（已在 .gitignore 中）
- 不要提交 `dist/`、`artifacts/`、`bin/`、`obj/`
- 不要在 1.0.0 之前创建 `preview` / `rc` / `release` 版本
