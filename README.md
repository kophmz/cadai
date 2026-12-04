# CadAI —— AutoCAD AI 助手

在 AutoCAD 里用自然语言读写图纸：查实体、做统计、批量绘制、移动/旋转/缩放、改图层颜色、删除、撤销。

- 面板直接停靠在 CAD 里，不用切窗口
- 34 个工具，读、算、改、画、审都有
- 写操作默认先预览，批量改动全成或全不写
- 支持 DeepSeek / 通义千问 / 智谱 / 混元 / MiniMax / Kimi，也可自定义

---

## 兼容版本

按运行时分成两个包，都只支持 x64：

| 产物 | 目标框架 | 覆盖版本 |
|---|---|---|
| `dist/net472-acad2015-2024/` | net472 | AutoCAD 2015 ~ 2024 |
| `dist/net8-acad2025-2027/` | net8.0-windows | AutoCAD 2025 ~ 2027 |

---

## 编译

需要 .NET SDK 8。不用装 AutoCAD，API 从 NuGet 包 `AutoCAD.NET` 取。

```bat
build.cmd
```

只编一个：

```bat
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net472 -o dist\net472-acad2015-2024
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net8.0-windows -o dist\net8-acad2025-2027
```

`-t:Rebuild` 不能省，增量构建可能发旧 DLL。想对着本机真实安装的 AutoCAD 编，加 `-p:AcadDir="D:\Program Files\Autodesk\AutoCAD 2018"`。

---

## 加载

1. `SECURELOAD` 若为 1，用 `TRUSTEDPATHS` 把对应产物目录加进受信任路径
2. `NETLOAD` 选对应目录的 `CadAi.Acad.dll`
3. 命令行出现 `[CadAI] 已加载，服务地址 http://127.0.0.1:xxxxx/chat.html`
4. 输入 `AICHAT` 唤起面板

| 命令 | 作用 |
|---|---|
| `AICHAT` | 唤起面板 |
| `AIHIDE` | 隐藏面板（服务继续跑） |
| `AIWEB` | 改用系统浏览器打开 |
| `AICFG` | 打开 `config.json` |
| `AIPROV` | 列出并切换供应商 |
| `AICHECK` | 图纸自检 |
| `AISTATUS` | 查看服务地址 |
| `AISTOP` | 停掉本地服务 |

面板会跟随 CAD 深/浅色主题。

---

## 配置

面板右上角「设置」按供应商维度配置，切换供应商即换整套 endpoint / key / model。

| 供应商 | api_url | 备注 |
|---|---|---|
| DeepSeek | `https://api.deepseek.com/v1` | 支持图片输入 |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | 必须带 `/compatible-mode` |
| 智谱AI | `https://open.bigmodel.cn/api/paas/v4` | 必须带 `/paas/v4` |
| 腾讯混元 | `https://api.hunyuan.cloud.tencent.com/v1` | |
| MiniMax | `https://api.minimax.chat/v1` | |
| Kimi | `https://api.moonshot.cn/v1` | |

其它厂商选「自定义」，填自己的端点，协议可选 `openai` / `anthropic` / `gemini`。

```json
{
  "suppliers": {
    "DeepSeek": {
      "api_key": "sk-...", "api_url": "https://api.deepseek.com/v1",
      "model": "deepseek-flash", "max_tokens": 16384
    }
  },
  "current_supplier": "DeepSeek",
  "vision_model": "",
  "chat_model_supports_vision": false
}
```

完整样例见 [`docs/config.example.json`](docs/config.example.json)。改配置请改 `suppliers` 里对应条目。

**视觉模型**默认不分流，图片直接发给当前模型。要单独指定就填 `vision_model`（如 `qwen-vl-max`），默认与主模型共用同一个 Key。

**环境变量**优先级最高且不落盘：`CADAI_API_KEY`、`CADAI_API_URL`、`CADAI_MODEL`、`CADAI_VISION_MODEL`。

**长期记忆**是数据根下的 `memory.md`，每轮注入 system prompt，适合写图层命名、单位、比例这类每次都重复的约定。面板「设置 → 长期记忆」可编辑。

**max_tokens** 日常问答 4096 够用，长文档 8192 ~ 16384，别贴模型上限，只会让它有空间啰嗦。

数据根、缓存、skill 机制等细节见 [`docs/STRUCTURE.md`](docs/STRUCTURE.md) 与 [`BUILD-FOR-AI.md`](BUILD-FOR-AI.md)。

---

## 工具清单

**读 / 量算**

| 工具 | 说明 |
|---|---|
| `get_drawing_info` | 文件、单位、实体数、图层、块、选择集 |
| `get_selected_entities` | 用户说「这些/选中的」时先调它 |
| `find_entities` | 至少给一个过滤条件，上限 200 |
| `query_entity` | 单个实体全量属性 |
| `get_entities_stats` | 一次遍历聚合，支持按 XData 分组 |
| `measure` | 汇总长度/面积，或两点距离、dx/dy、方位角 |
| `list_raster_images` | 光栅图元数据 |
| `show_raster_image` | 读像素交给视觉模型，单轮最多 3 张 |
| `capture_view` | 虚拟打印当前视图为 PNG |
| `zoom_to` | 按 handle / extents / 中心点设视图 |

**文件**：`read_file`、`write_file`、`list_files`，白名单 + 先预览后确认。

**写入**

| 工具 | 说明 |
|---|---|
| `transform_entities` | move / copy / rotate / scale / set_layer / set_color / set_linetype / mirror / offset；offset 传 `distance`，正负定方向，原对象保留、新曲线回 `new_handles` |
| `draw_entities` | 批量 line / polyline / circle / arc / text / table |
| `replace_text` | 默认只预览，写入需 `dry_run=false` + `confirm=true` |
| `delete_entity` | 必须 `confirm=true` |
| `undo` | 撤销 CadAI 自己的写入 |

**图纸级**

| 工具 | 说明 |
|---|---|
| `new_drawing` | 已存在会拒绝，覆盖需 `overwrite=true` + `confirm=true` |
| `open_drawing` | 已打开只切图，`readonly=true` 只读打开 |
| `save_drawing` | 默认预览，`confirm=true` 才落盘 |
| `close_drawing` | 必须给 `path` 或 `discard=true` |

**维护 / 校验**

| 工具 | 说明 |
|---|---|
| `set_units` | 只改 INSUNITS，不动几何 |
| `purge_unused` | 默认只回候选数量，`confirm=true` 才清 |
| `set_layer_state` | 开关、冻结、锁定；当前层/0 层/Defpoints 跳过 |
| `check_drawing` | 只读自检 10 项，改完必须调 |
| `apply_ops` | 原子批，全成或全不写，默认 dry-run |
| `get_text_styles` | 列出文字样式，标出本机缺失的字体 |
| `set_style_font` | 改文字样式字体，默认只预览 |

**坐标与拾取**

| 工具 | 说明 |
|---|---|
| `compute_points` | 轴网求交、对象取点、两点等分，返回坐标串 |
| `annotate_coordinate` | 批量标建筑/测量坐标 |
| `pick` | 算不出位置时让用户点或框选 |

命令行坐标按当前 UCS 解析，非世界 UCS 的图要传 `wcs=true`。

---

## 安全约定

- `replace_text`、`delete_entity`、`save_drawing`、`close_drawing` 都要显式 `confirm=true`
- `apply_ops` 默认 `dry_run=true`，预演与真做走同一条代码路径，不会出现「预览 12 处、实际改 13 处」
- `read_file` / `write_file` 有路径白名单；`write_file` 拒绝写可执行脚本
- 错误统一返回 `error` + `code` + `suggestion` + `detail`

---

## 加新工具

见 [`docs/ADD_TOOL.md`](docs/ADD_TOOL.md)。

---

## 许可

[MIT License](LICENSE)。可自由使用、修改、分发，包括商业用途，保留版权声明即可。

`BUILD-FOR-AI.md` 是给 AI 助手看的施工说明，换模型或换人接手时先让它读这份。
