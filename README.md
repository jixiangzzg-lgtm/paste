# PasteTool

一个本地运行的 Windows 剪贴板历史工具。第一版支持文本、链接和图片，不需要登录或安装第三方依赖。

## 运行

系统要求：Windows 10/11，已启用 .NET Framework 4.x（Windows 10/11 通常自带）。

在 PowerShell 中进入本目录，执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\run.ps1
```

也可以直接双击 `bin\PasteTool.exe`。程序启动后显示历史面板；关闭面板后继续驻留系统托盘。

## 使用

- 正常复制文本、链接或图片，工具会自动保存历史。
- 默认按 `Ctrl+Space` 打开历史面板；面板打开时再次按 `Ctrl+Space` 会像 `Esc` 一样隐藏到托盘。隐藏后也可以再次双击 `PasteTool.exe` 打开。输入关键词筛选，方向键选择，回车或点击“粘贴”会粘贴到之前的窗口；双击条目只复制到系统剪贴板，面板保持打开。
- 预览区支持拖动中间分隔线调整宽度。文本记录可以直接编辑，点击“保存修改”后写回历史。
- 从托盘打开面板时，选择“粘贴”会把内容放回系统剪贴板；之后可在目标应用中手动按 `Ctrl+V`。
- 选中条目后可置顶或删除；按 `Delete` 也可删除。
- 右键托盘图标可暂停记录、打开设置、清空普通或全部历史、退出。
- 设置中可调整快捷键、普通记录的保留天数、最大条数，以及按进程名排除应用。点击快捷键输入框后按新的组合键，保存后立即生效。

## 数据与隐私

历史记录、图片和设置保存在 `%LOCALAPPDATA%\PasteTool`，仅在本机使用。默认排除 `1password`、`bitwarden`、`keepass`、`keepassxc` 进程；建议按实际使用的敏感应用补充排除列表。应用排除优先依据剪贴板所属进程，不能保证识别所有敏感内容。错误日志位于同目录的 `errors.log`。

第一版的边界：文本以纯文本保存和粘贴；暂不保存富文本格式、文件列表或跨设备数据。单条文本超过 100 万字符、图片编码后超过 10 MB 时跳过。如快捷键被其他应用占用，可通过托盘打开面板并修改。

开发进度与已知问题见 [开发文档](DEVELOPMENT.md)。
