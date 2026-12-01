# Library of Ruina Workshop Uploader

面向《废墟图书馆》（Library of Ruina）Steam 创意工坊的单文件 WPF 上传与发布工具，支持图形界面管理、五语种工坊信息同步发布，以及面向脚本和 AI Agent 的 CLI / JSON 自动化调用接口。

## 主要功能

- **上传与更新工坊模组**：支持新建创意工坊物品，或通过 Workshop ID / 完整工坊链接更新已有模组。
- **五语种工坊同步发布**：支持同步管理与发布简体中文（`schinese`）、繁體中文（`tchinese`）、English（`english`）、日本語（`japanese`）和 한국어（`koreana`）五套标题与描述；内置 BBCode 快捷格式工具栏与实时预览，更新单语种时自动保护另一项字段不被 Steam 清空；更新说明（ChangeLog）全语种共享，提交成功后自动清空防重复发布。
- **远端信息拉取与项目记忆隔离**：可直接从 Steam 拉取已有模组的标题、标签、描述、可见性与预览图；欢迎页以封面卡片展示最近项目并按项目独立记忆目录、工坊 ID 与配置；本地配置文件异常时自动备份 `.bak` 防止历史丢失。
- **便捷的目录与预览图导入**：支持现代资源管理器文件夹选择弹窗、路径粘贴与直接拖放模组目录或预览图；内置等比缩放适配小屏窗口。
- **CLI / JSON 自动化接口**：支持命令行与纯 JSON 输出，方便脚本或 AI 工具检查、拉取、配置并发布模组；原生诊断日志自动隔离至 `stderr`，保证 `stdout` 输出纯净。
- **界面多语言与单文件运行**：界面支持简体中文、English、日本語、한국어即时切换；Release 构建为单个 Windows x64 可执行文件，自动检测 .NET Framework 4.8。

## 运行环境

- Windows 10 / 11（x64）
- 已启动并登录 Steam 客户端
- .NET Framework 4.8（Windows 10/11 默认已内置）

可直接从 [Releases](https://github.com/SouleRed/LibraryOfRuina-Workshop-Uploader/releases) 下载最新版 `SteamworkUploader.exe` 运行。

## 图形界面使用

1. 启动并登录 Steam 客户端。
2. 运行 `SteamworkUploader.exe`。
3. 通过文件夹选择弹窗、粘贴路径或直接拖放导入模组根目录。
4. 核对模组信息、封面预览图与多语种标题/描述，选择新建上传或填写 Workshop ID / 链接进行更新。
5. 设置可见性与更新日志后开始发布。

程序会从模组根目录的 `StageModInfo.xml` 读取基础信息：

```xml
<Workshop>
  <Title>Example title</Title>
  <Description>Workshop description</Description>
  <Tag>Mod|Invitation</Tag>
  <PreviewImage>preview.jpg</PreviewImage>
</Workshop>
```

当 `PreviewImage` 为空或指向的文件不存在时，会回退读取根目录的 `preview.jpg`。

## CLI / JSON 接口

程序内置完整的命令行与 JSON 文档，可直接执行以下命令查看详细用法和字段 Schema：

```powershell
# 查看内置使用指南与示例
.\SteamworkUploader.exe guide

# 查看 JSON 输入/输出结构定义
.\SteamworkUploader.exe schema
```

常用子命令：

| 命令 | 说明 |
| --- | --- |
| `guide` / `help` | 输出内置命令行与 AI 调用指南 |
| `schema` | 输出各命令的 JSON Schema 定义 |
| `list` | 列出已记忆的本地模组项目（支持 `--brief` 省略长文案内容） |
| `inspect` | 检查本地模组目录与 `StageModInfo.xml` 元数据 |
| `fetch` | 从 Steam 创意工坊拉取指定物品的远端信息 |
| `configure` | 更新项目的本地配置、多语种文案、顶层共享 `changeLog` 或目标工坊 ID |
| `open` | 直接在图形界面中打开指定模组目录 |
| `publish` | 执行创意工坊上传或更新（支持 `--dry-run`、`--confirm`、`--page-only` / `--no-page-only`、`--include-description` / `--no-include-description`、`--change-log <text>` / `--no-change-log`、`--visibility` 与 `--out <file>`） |

> **提示**：更新说明（`changeLog`）为全语种共享的顶层字段（留空即不提交；`copies[].changeLog` 仅保留旧输入兼容）。通过 `--change-log` 或 `--no-change-log` 临时覆盖时，不会修改或清空项目已保存的草稿。

## 从源码编译

需要 Windows x64、.NET 8 SDK 或更新版本，以及 .NET Framework 4.8 开发包。

```powershell
# Debug 构建
dotnet build .\src\SteamworkUploader.csproj -c Debug

# Release 单文件构建（通过 Fody/Costura 内嵌依赖）
dotnet build .\src\SteamworkUploader.csproj -c Release
```

构建产物位于 `src\bin\Debug` 或 `src\bin\Release`。Steamworks 依赖固定存放在 `src\Dependencies`，不会在编译时额外下载 `Facepunch.Steamworks` 包。

## 开源说明

项目依据 [MIT License](LICENSE) 开源，并基于 [Flestal/SteamworkUploader](https://github.com/Flestal/SteamworkUploader) 的上传思路重新实现。第三方组件与致谢信息见 [NOTICE.md](NOTICE.md)。

本项目与 Project Moon、Valve 及原项目作者无官方关联。
