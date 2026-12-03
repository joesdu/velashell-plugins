# AGENTS.md

> 给 AI 代理与新加入者的操作约定。**动手之前先读完本文件,以及它指向的文档。**

## 零、红线速查

> 最容易被漏掉的硬规则:动手前逐条对照,提交前再对一遍。细则见后文各节,与后文冲突时以后文为准。

1. **提交信息与 PR 描述不附加 AI 工具署名**:不加 `Co-Authored-By: Claude …`,也不加 `🤖 Generated with Claude Code` 之类的行。
2. **改了行为、接口、配置项、命令行、构建流程或版本纪律,必须同时在 velashell-docs 提 PR**(`zh/` 与 `en/` 一起改,两个 PR 正文互相引用);各插件的设计取证在 velashell-docs,改了设计取舍要回写对应那篇。
3. **统一发布列车**:一次 Release,所有插件同一个版本号(`VelaPluginsVersion`),它就是各插件 `plugin.json` 里的 `version`。只用 `pwsh scripts/Set-Version.ps1 <版本>` 写,不要手改;CI 有「Version consistency check」,手改会红。
4. **SDK 版本不是 `VelaPluginsVersion`**:它是 `Directory.Packages.props` 里 `VelaShell.PluginSdk.Build` 与 `VelaShell.PluginSdk.Testing` 两行的字面量(同一个号),`Directory.Build.props` 里不要加 `VelaSdkVersion`。
5. **需要 SDK 里还没发布的契约时,编译不过是预期内的**:不要 `dotnet pack` 本地包、不要加本地 NuGet 源、不要把版本指到还不存在的号,只交代「需要先发一版 SDK」。
6. **RDP 协议栈(`src/VelaShell.Rdp`)的行为依据只有微软协议规范与真实 Windows 服务器实测**:不要把 FreeRDP 等开源实现当依据或写进注释;文件头与 `THIRD-PARTY-NOTICES.txt` 里的「Code adapted from FreeRDP」是来源声明,不许删,新增改编代码要同步登记。
7. **三个平台(Windows / macOS / Linux)行为必须一致**:`OperatingSystem.Is*` 分支要写明原因,并有该平台上真实运行过的测试或实测记录。
8. **调用的实参列表里不许出现 `await`**(如 `Assert.AreSequenceEqual(content, await …)`):`byte[]` / 集合实参会隐式转成 `ReadOnlySpan<T>`,`await` 真挂起后它变空,编译器不报,表现为「本地绿、CI 红」。先 `await` 到局部变量。
9. **P/Invoke 用 `LibraryImport`**:显式写 `EntryPoint`(不靠 A/W 后缀探测)、字符串编码与 `SetLastError`;目前仅 Rdp 的 `WindowsVirtualFileClipboard.cs` 因 COM 封送保留 `DllImport`,新增 `DllImport` 必须在旁边写明具体限制。
10. **配色走宿主的 `Vela*` 令牌**(`DynamicResource`,取自宿主 `DESIGN.md`),不发明新令牌;新增界面不要写死色值。现有的字面色值是历史遗留,碰到时优先改成令牌:Redis 的 `RedisPanelStyles.axaml`(按键类型着色)与 `RedisWorkspaceView.axaml`(三处 `#B0000000` 遮罩)、Mongo 图表系列色、DockerPanel 的 `DockerBrand` 品牌色与 `#01000000` 命中测试面。`tests/*/HostTheme/` 里的色值是测试对宿主令牌的仿制,不算。
11. **出包后 CI 会检查**:`.vpx` 里不得泄漏共享程序集,RDP 的托管 GFX 依赖与声明文件、VNC 引擎必须随包;新增依赖要同时核对这几项。
12. **`dev` 上没有未合并的 PR 时,一律直接在 `dev` 提交,并从 `dev` 创建 PR 合并到 `main`**,不要为此另开 `feat/xxx` / `fix/xxx` 分支;PR 描述写明主要改动,以及是否涉及文档(涉及则附文档链接)。

## 一、开工前必读:velashell-docs

VelaShell 生态的**全部文档**集中在一个仓库:
**[VelaShell/velashell-docs](https://github.com/VelaShell/velashell-docs)**。
本仓库**不放** `docs/`、`docs-en/` —— 设计手册、开发规范与开发文档都在那边。

**在动任何代码之前**,先把下表中与你要改的部分相关的几篇读掉。跳过这一步直接改,
结果通常是两种:与既有设计冲突,或者重复实现一个已经存在的能力。

| 位置 | 内容 |
| --- | --- |
| [`zh/host/`](https://github.com/VelaShell/velashell-docs/tree/main/zh/host) | 宿主分层架构与依赖方向、工程化重构蓝图、交互与界面规格、快捷键参考、设置项审计,以及 SFTP / FTP / Telnet / 串口 / Redis / S3 / 系统密钥链等可行性调研 |
| [`zh/plugins/`](https://github.com/VelaShell/velashell-docs/tree/main/zh/plugins) | 插件系统设计蓝图 01–15(进程模型、IPC 协议、权限系统、UI 扩展、威胁模型、路线图)与[进度总览 STATUS](https://github.com/VelaShell/velashell-docs/blob/main/zh/plugins/STATUS.md) |
| [`zh/sdk/`](https://github.com/VelaShell/velashell-docs/tree/main/zh/sdk) | 插件契约 SDK 参考、SDK 仓库的发版流程 |
| [`zh/cli/`](https://github.com/VelaShell/velashell-docs/tree/main/zh/cli) | `vela-plugin` 命令行手册、CLI 仓库的发版流程 |
| [`zh/templates/`](https://github.com/VelaShell/velashell-docs/tree/main/zh/templates) | 插件开发指南、打包与发布、模板仓库的发版流程 |

英文镜像在 [`en/`](https://github.com/VelaShell/velashell-docs/tree/main/en),与 `zh/` 同构。
[仓库首页](https://github.com/VelaShell/velashell-docs)有按「我想做什么」组织的快速入口表。

## 二、涉及文档的改动一律同步到 velashell-docs

**这是本文件最重要的一条。**

- 本仓库里**不新建** `docs/`、`docs-en/` 或任何成体系的文档目录。要写文档,去 velashell-docs 开 PR。
- 改了代码,而**行为、接口、配置项、命令行、构建流程或版本纪律**与现有文档对不上时,
  必须**同时**在 velashell-docs 提一个 PR 把文档改过来。两个 PR 在正文里互相引用,一起合。
  只改代码不改文档,等于让文档开始骗人 —— 而文档是别人照抄的。
- velashell-docs 的 `zh/` 与 `en/` 是**互为镜像**的两棵树,文件一一对应。改了中文就要改英文,
  反之亦然。漏一边,两棵树就开始漂。
- velashell-docs 内部的互相引用**一律走相对路径**(如 `../templates/dev-guide.md`),
  不要写回 GitHub 绝对 URL —— 文档集中到一个仓库,消掉的正是那种一改路径就断的跨仓库链接。
- **例外**:留在代码仓库里的少数几份文件不适用上述规则,因为它们服务的是「在这个仓库里写代码」
  这件事,搬走只会离使用场景更远。各仓库的例外清单见下面第三节。

## 三、本仓库:velashell-plugins(第一方插件)

Redis / S3 / Telnet / 串口 / Docker 面板等第一方插件,以 Release 资产 `.vpx`(每插件一份,已签名)交付。

### 构建与打包

```bash
dotnet build VelaShell.Plugins.slnx
dotnet build plugins/VelaShell.Plugin.Redis -t:PackVpx     # 单个插件出 bin/vpx/*.vpx
dotnet build build/PluginBundle.proj -c Release -t:PackAllVpx -p:VelaSigningKey=<key.pem>
```

本仓库的插件与第三方插件走**完全同一条路径**:从 nuget.org 引用 `VelaShell.PluginSdk.Build`。
第一方插件因此天然是 SDK 包的第一个用户 —— 包坏了我们自己先撞上,而不是等插件作者来报。
SDK 的版本是 `Directory.Packages.props` 里 `VelaShell.PluginSdk.Build` 与 `VelaShell.PluginSdk.Testing`
两行的**字面量**(同一个号),包只从 nuget.org 来:本仓库没有 `nuget.config`(064cee7 已删),
也没有 `VelaSdkVersion` 属性,`-p:` 覆盖不了它。插件要用 SDK 里还没发布的契约时,
等 SDK 发版之后把这两行一起抬上去;目标宿主的 Avalonia/AvaloniaEdit 版本由本仓库的 `VelaAvaloniaVersion` / `VelaAvaloniaEditVersion` 和 `Directory.Packages.props` 维护,构建期按 `VELAP1000` / `VELAP1001` 核对。Serial/Telnet 及其测试对已发布的旧 `.Build` 只启用中央传递版本钉住,不添加 Avalonia 直接依赖;待 SDK 移除旧传递依赖后可删掉这层桥;
在那之前用到新面的插件编译不过是预期内的,`plugin.json` 的 `minSdkVersion` 也等包发布了再改。
**不要**为了先编过去到 sdk 仓库 `dotnet pack` 本地包、加本地源,或把版本指到一个还不存在的号 ——
见 sdk 仓库 AGENTS.md「版本号不归你定」。`.Build` 发版前的端到端验证由 sdk 仓库自己的
`scripts/Invoke-Smoke.ps1` 负责。

### 写插件之前必须读的

- [开发指南](https://github.com/VelaShell/velashell-docs/blob/main/zh/templates/dev-guide.md) —— 清单、生命周期、能力 API、隔离模式、测试、性能纪律
- [SDK 参考](https://github.com/VelaShell/velashell-docs/blob/main/zh/sdk/sdk-reference.md) —— 契约表面与能力域一览
- [权限系统](https://github.com/VelaShell/velashell-docs/blob/main/zh/plugins/06-permission-system.md)与[威胁模型](https://github.com/VelaShell/velashell-docs/blob/main/zh/plugins/12-security-threat-model.md) —— 申请任何敏感能力前

各插件的设计取证也在 velashell-docs:Redis 见
[`zh/host/Redis客户端插件化调研与设计.md`](https://github.com/VelaShell/velashell-docs/blob/main/zh/host/Redis客户端插件化调研与设计.md),
S3 见 [`zh/host/S3协议插件化设计.md`](https://github.com/VelaShell/velashell-docs/blob/main/zh/host/S3协议插件化设计.md),
Telnet / 串口见 [`zh/host/Telnet与串口可行性调研.md`](https://github.com/VelaShell/velashell-docs/blob/main/zh/host/Telnet与串口可行性调研.md),
MongoDB 见 [`zh/host/MongoDB工作台插件设计.md`](https://github.com/VelaShell/velashell-docs/blob/main/zh/host/MongoDB工作台插件设计.md)。
**改了这些插件的设计取舍,要回写对应那篇。**

Docker 面板是个例外:它从独立仓库 `VelaShell.Plugin.DockerPanel` 并进来(2026-09-11),
设计取证留在插件目录自己的 [`README.md`](plugins/VelaShell.Plugin.DockerPanel/README.md) 与
[`plan.md`](plugins/VelaShell.Plugin.DockerPanel/plan.md)(后者是对着
`VelaShell.Plugin.DockerPanel.pen` 的 19 个画板逐条核对的完成度快照)。
这三份是上面第二节说的那类**例外**:它们服务的是"在这个目录里改这个插件",
跟着代码走比搬进 velashell-docs 更有用。

### 视觉对齐宿主

插件面板的几何与配色取自宿主的
[`DESIGN.md`](https://github.com/joesdu/VelaShell/blob/main/DESIGN.md),不发明新令牌:
36px 文档头 / 26px 列头 / 28px 行 / 24px 状态条。刻意偏离要在 README 里写明理由。

### 留在本仓库的文档

`README.md`、`LICENSE`,以及各插件目录下的 `README.md`(该插件自己的实现说明与偏离记录)。

### RDP 协议栈:行为依据只有微软协议规范

`src/VelaShell.Rdp` 的行为依据只有微软公开的协议规范(MS-RDPBCGR、MS-CSSP、MS-RDPEGDI、
MS-RDPEGFX、MS-RDPEFS、MS-RDPECLIP 等),以及对真实 Windows 服务器的实测结果。

- **不要**把任何开源 RDP 实现(包括 FreeRDP)当成设计依据、对照标准或"应该怎么做"的理由。
  不要写"like FreeRDP"、"与 FreeRDP 一致"这类注释、提交信息或审查意见。需要依据时,引用规范里的结构名或章节。
- 少数文件头部和 `THIRD-PARTY-NOTICES.txt` 里有 "Code adapted from FreeRDP …" 字样。那是 Apache-2.0
  要求保留的**来源声明**,不是行为依据,也**不许删除**。新增改编代码时,同步补全这两处的登记。
- 三个平台(Windows / macOS / Linux)的行为必须一致。按 `OperatingSystem.Is*` 分支的逻辑要写明原因,
  并且要有在该平台上真实运行过的测试或实测记录。

### 测试:不要把 `await` 写进带集合实参的断言里

本仓库跑在 `net11.0` + `LangVersion preview`(C# 的 first-class span)。在这套语义下,
`byte[]` / 集合表达式实参会**隐式转成 `ReadOnlySpan<T>`** 再传进
`Assert.AreSequenceEqual`、`MemoryExtensions.SequenceEqual`、`StartsWith`、`IndexOf` 之类的重载。

于是这一行是错的:

```csharp
Assert.AreSequenceEqual(content, await File.ReadAllBytesAsync(local));   // ❌
```

实参从左往右求值:`content` 先转成 `ReadOnlySpan<byte>`,然后在第二个实参的 `await` 处挂起。
span 是 ref struct,跨不了挂起点 —— 恢复之后拿到的是**空 span**,断言无条件失败。
编译器**不报错也不告警**,只有真正走异步(await 没同步完成)时才现形,
表现为「单跑绿、一起跑红」「本地绿、CI 红」的假不稳定。

正确写法是先把 `await` 落到局部变量:

```csharp
byte[] downloaded = await File.ReadAllBytesAsync(local);                 // ✅
Assert.AreSequenceEqual(content, downloaded);
```

同一条规则适用于任何 span 接收者或 span 实参的调用:**调用的实参列表里不许出现 `await`**。

### 原生互操作:优先 LibraryImport

- 所有新增或修改的 P/Invoke(含测试与脚本)优先使用 `LibraryImport` 与 `static partial` 方法。
- 只有源生成封送确实不支持且不能用等价的原生签名简单表达时,才保留 `DllImport`;在声明旁说明具体限制(例如经典 COM 接口或 `STGMEDIUM.pUnkForRelease` 的运行时 COM 封送)。
- 保持原生 ABI、调用约定、结构布局、缓冲区长度、句柄/回调生命周期与 `SetLastError` 语义。显式声明字符串编码及 Win32 `BOOL` 封送。
- `LibraryImport` 不自动探测 `A` / `W` 后缀:方法名不等于实际导出名时必须设置 `EntryPoint`,如 `QueryContextAttributesW`;不要把 `StringMarshalling.Utf16` 当作入口点后缀选择。
- 迁移后编译受影响项目并运行相关平台回归测试,验证实际入口点与封送行为,不能仅凭编译通过认定运行时兼容。

### 提交约束

- **所有提交信息与 PR 描述都不要附加 Claude Code 等 AI 工具的作者信息** —— 不加 `Co-Authored-By: Claude …` 行,也不加 `🤖 Generated with Claude Code` 之类的署名。VelaShell 下所有仓库一致适用。
- **`dev` 分支上没有未合并的 PR 时,提交与建 PR 都走 `dev`**:直接在 `dev` 上提交,再从 `dev` 创建 PR 合并到 `main`,无需另开分支来合并。只有 `dev` 上已经有未合并的 PR、需要并行处理另一件独立的事时,才按 `feat/xxx` / `fix/xxx` 另开分支(`xxx` 为简短英文描述,不许用中文)。
