# docs/ —— 目录导航

这个目录只有两类东西：现行文档，和打包资源。先看这张表再找文件。

## 一、现行文档（改代码前先读这些）

| 文件 | 管什么 | 什么时候读 |
|---|---|---|
| `DECISIONS.md` | 已定决策、已否决方向、推翻记录 | 想提新方案前 —— 先查是不是已经否过了 |
| `TODO.md` | 还没做的活，按执行顺序 + 验收标准 | 开工前 |
| `PROTOCOLS.md` | 多协议翻译要点、错误码与 `outcome`/`retryable` 语义 | 改 LLM 协议或错误处理时 |
| `STRUCTURE.md` | 文件/目录结构、分发包内容、多机部署检查表 | 打包、部署、排查装不上时 |
| `ADD_TOOL.md` | 加一个新工具的四处改动 + 三种闸门范式 | 加工具时照抄 |

`DECISIONS.md` 与 `TODO.md` 分工：**前者管「为什么这么做、为什么不那么做」，后者只管还没做的活。** 已否决的方向一律不再重提。

## 二、打包资源（不是文档，别当文档改）

`package.cmd` 硬编码从本目录取这些文件，**改名或挪动会直接断掉打包链路**：

| 文件 | 谁在用 |
|---|---|
| `copy-release-docs.ps1` | `package.cmd:51` —— 按文件名从本目录取 9 个文件拷进 `release\CADAI\` |
| `make-packagecontents.ps1` | `package.cmd:55` —— 生成 `PackageContents.xml` |
| `package-zip.ps1` | `package.cmd:59` —— 打 zip 并校验包内无密钥 |
| `install-autoload.bat` / `uninstall-autoload.bat` / `check-install.bat` / `package-for-sharing.bat` | 随包分发 |
| `release-README.txt` / `manual-install-steps.txt` / `scripts-readme.txt` / `users-readme.txt` | 随包分发 |
| `config.example.json` | 配置模板，随包分发 |
| `PackageContents.xml` | bundle 清单模板 |

`copy-release-docs.ps1` 取的 9 个文件：`release-README.txt`、`config.example.json`、`install-autoload.bat`、`uninstall-autoload.bat`、`check-install.bat`、`package-for-sharing.bat`、`manual-install-steps.txt`、`scripts-readme.txt`、`users-readme.txt`。

## 三、不在仓库里的东西

| 内容 | 在哪 |
|---|---|
| 验收/评测脚本（23 个 `test_*.py`、`regress.py`、`routing_bench.py` 等 30 个） | 与工程根平级的 `CADAI-tests/`，登记表见该目录 `README.md` |
| 设计稿、审计报告、优化方案等过程稿 | 已删除，结论都在 `DECISIONS.md` 与代码注释里；`git log` 可追 |
