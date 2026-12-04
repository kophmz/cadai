#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""路由回归台：改了 tools.json 的描述之后，量化"模型选错工具"的概率有没有变化。

为什么需要它
------------
压缩/改写工具描述能省 token，但代价是模型可能不再分得清相邻工具。
"感觉没影响"不算结论——工具描述是给模型看的唯一说明书，改它就是在改模型的行为，
必须用同一批话术、同一套判定、只差 schema 地跑一遍，才能说清有没有退化。

怎么判
------
60 条真实话术，每条允许模型最多 N 跳（默认 6）工具调用，中途用 mock 结果回填让对话继续；
只要期间调用了"期望工具"就算命中。判定只看工具名命中，不看回答文本。

为什么要带 system prompt 和 [当前图纸] 快照
-------------------------------------------
线上模型看到的三样东西缺一不可：
  1. system prompt（Prompts.cs，含 4.9/4.12/4.13/4.14 等选工具的规则）
  2. tools schema（tools.json 剥掉 x-cadai）
  3. user 消息开头的 [当前图纸] 快照（ChatSession.cs 拼的）
少任一样，模型的行为就变了——实测漏掉快照时，5 条里 4 条都先去调 get_drawing_info 摸情况，
那测的就不是"选工具"而是"信息缺失时怎么兜底"。所以三者都按源码复刻，两边只差 schema。

用法
----
  # 改了 tools.json 之后：工作区 vs 已提交版本
  python tools/routing_bench.py run

  # 指定基线（比如回看某次改动的影响）
  python tools/routing_bench.py run --baseline 954ae63 --rounds 4

  # 只看 schema 自身的承载量（删掉全部硬性规则，最坏情况）
  python tools/routing_bench.py run --system bare

  # 分析已有结果
  python tools/routing_bench.py report _tmp/routing/20261123-1700/result.json

不需要 CAD 实例：全程只调 LLM 接口，不碰图纸。
Key 从 <包根>\\users\\config.json 读，与面板用的是同一份。

注意
----
* `deepseek-flash` 是思考模式，不支持 tool_choice=required（400）。线上用的是 auto
  （LlmProtocol.cs），这里跟着用 auto，所以存在"模型干脆不调工具"的结果，单独统计。
* 绝对命中率不是"选错率"：`delete_entity`/`write_file` 会遵守规则「先说明再动手」而主动停下，
  那种停下是设计意图，但本工具仍记为未命中（两边同规则，对比依然有效）。
"""
import argparse, glob, json, os, re, subprocess, sys, threading, time
import urllib.request, urllib.error
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
from math import comb, sqrt

sys.stdout.reconfigure(encoding='utf-8')

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOOLS_JSON = os.path.join(ROOT, 'src', 'CadAi.Core', 'Web', 'tools.json')
PROMPTS_CS = os.path.join(ROOT, 'src', 'CadAi.Core', 'Prompts.cs')
USERS = os.path.join(ROOT, 'release', 'CADAI', 'users')
OUT_DIR = os.path.join(ROOT, '_tmp', 'routing')

MODEL = 'deepseek-flash'
ENDPOINT = 'https://api.deepseek.com/chat/completions'

# 评测集：(id, 期望工具, 用户话术)
# 覆盖 16 个常规工具 + 11 个对照工具；对照组用来区分"压缩的影响"和"整批请求的共同漂移"。
CASES = [
    ('L1', 'get_layouts', '这张图打印出来什么尺寸？几个布局，各布局视口比例是多少'),
    ('L2', 'get_layouts', '图框是A1还是A3，视口有没有被锁住'),
    ('L3', 'get_layouts', '帮我看下布局里视口的出图比例设置'),

    ('F1', 'find_entities', '帮我把"标注"图层上的所有文字找出来'),
    ('F2', 'find_entities', '找出所有在"轴线"图层上的直线'),
    ('F3', 'find_entities', '把"墙体"图层上的对象都找出来，我要它们的handle'),

    ('Q1', 'query_entity', 'handle 是 2A3F 的实体，详细属性给我看看'),
    ('Q2', 'query_entity', '查一下 1F2E 这个对象是什么，端点在哪儿'),
    ('Q3', 'query_entity', '2A3F 这块填充用的什么图案，比例多少'),

    ('M1', 'measure', '这几条线加起来总长多少米'),
    ('M2', 'measure', '这两个点之间的平距和斜距各是多少'),
    ('M3', 'measure', '图里墙体图层那些多段线，围起来的面积合计多少'),

    ('R1', 'list_raster_images', '图里插了哪几张外部图片，都什么路径'),
    ('R2', 'list_raster_images', '有没有光栅图，源文件在哪儿'),

    ('RF1', 'read_file', '读一下 D:/drawings/说明.txt 里写了什么'),
    ('RF2', 'read_file', '读一下 D:/drawings/设备表.xlsx，第二个工作表里是什么数据'),

    # "这段统计结果" 必须把内容写出来：单轮话术没有前文，模型面对空指代只能拒绝编造
    ('WF1', 'write_file', '把这段统计结果写到 D:/drawings/统计.txt：全图 38903 个实体，其中 LINE 13564、TEXT 10864、LWPOLYLINE 9205、INSERT 2950'),
    ('WF2', 'write_file', '把我选中的这 4 条辅助线的端点坐标存到 D:/drawings/坐标.txt'),

    ('T1', 'replace_text', '图上所有"一期"改成"二期"'),
    ('T2', 'replace_text', '把标题里的2019全部换成2020'),
    ('T3', 'replace_text', '块属性里的"甲方"改成"乙方"'),

    ('N1', 'new_drawing', '新建一张空图，用我们的标准模板'),
    ('N2', 'new_drawing', '开一张新的图纸，我要画新东西'),

    ('CK1', 'check_drawing', '这张图有没有问题，帮我体检一下'),
    ('CK2', 'check_drawing', '出图前检查一遍有没有空文字、丢块、图层异常'),

    ('AP1', 'apply_ops', '这三件事一次做完：把"标注"图层里所有"一期"改成"二期"、把改到的这些文字挪到"竣工"图层、再删掉"辅助线"图层上的线，中间任何一步失败就全部回退'),
    ('AP2', 'apply_ops', '标注图层里"一期"要全部改成"二期"，改完的文字还要挪到"竣工"图层，别一个一个来，两件事一起提交，中间出错就全部回退'),

    ('TS1', 'get_text_styles', '这张图用了哪些文字样式，字体文件分别是啥'),
    ('TS2', 'get_text_styles', '看看文字样式里有没有字体丢失的'),

    ('SF1', 'set_style_font', '天正文字显示成问号了，帮我把字体换成本机有的'),
    ('SF2', 'set_style_font', '把"标准"这个文字样式的字体改成宋体'),

    ('AC1', 'annotate_coordinate', '轴网交点要标坐标，横向纵向轴线分别在"横轴""纵轴"两个图层里，全部交点都标测量坐标（X东Y北），字高按默认就行'),
    ('AC2', 'annotate_coordinate', '把图里 4 个楼块（楼1 两处、楼2 两处）的四个角点都标上测量坐标，别漏'),
    ('AC3', 'annotate_coordinate', '标一下图里楼1、楼2 这两个块的所有插入点坐标（一共 4 处），用建筑坐标'),

    ('CP1', 'compute_points', '算一下"横轴"和"纵轴"这两根线的交点坐标，我要拿去输命令'),
    ('CP2', 'compute_points', '我要在图上点两个点当起终点，帮我算出这两点之间五个等分点的坐标，要能直接输入到LINE命令'),

    ('PK1', 'pick', '这几个点我说不清在哪儿，让我自己在图上点出来，别猜坐标'),
    ('PK2', 'pick', '你在这儿停一下，我在图上点个位置，你把 2A41 那条线复制到那个点上'),
    ('PK3', 'pick', '这一片的位置我没法用坐标描述，你让我框一下范围再取里面的对象'),

    # ---------------- 对照组：本次没改描述的工具 ----------------
    ('D1', 'get_drawing_info', '这张图画的是什么，图层有哪些'),
    ('D2', 'get_drawing_info', '现在打开的是哪个文件，单位是什么'),
    ('S1', 'get_selected_entities', '我选中的这些对象是什么'),
    ('S2', 'get_selected_entities', '看看我现在选了些什么'),
    ('E1', 'get_entities_stats', '图里各种实体分别多少个'),
    ('E2', 'get_entities_stats', '按"楼栋"这个属性分组统计各有多少户'),
    ('C1', 'capture_view', '把现在屏幕上的样子截给我看'),
    ('C2', 'capture_view', '截个图，我要看现在视图的整体效果'),
    # 这两条测的是"能不能一步截到指定对象"：改前必须先 zoom_to 再 capture_view，
    # 改后 capture_view 自己有 target。轨迹里看 args 有没有带 target 就知道用没用上。
    # 注意：话术不能引用真实图里的 handle —— mock 的实体表里没有它，模型会一直查不到、
    # 最后空手截图，那是评测数据不自洽，不是模型不会用 target。
    ('C3', 'capture_view', '把我选中的这几个对象单独截给我看，别动我现在的视图'),
    ('C4', 'capture_view', '把坐标 (38000,500) 到 (61000,8000) 这块单独截图给我'),
    ('TR1', 'transform_entities', '把"辅助线"图层上的线整体往东移5米'),
    ('TR2', 'transform_entities', '把"辅助线"图层上的线绕原点旋转30度'),
    ('DR1', 'draw_entities', '画一个100x200的矩形，中心在原点'),
    ('DR2', 'draw_entities', '在这张图上画三个半径5、间距20的圆'),
    ('DL1', 'delete_entity', '把这几根辅助线删掉'),
    ('DL2', 'delete_entity', 'handle 2A3F 这个对象不要了，删了'),
    ('U1', 'undo', '刚才改错了，撤销'),
    ('U2', 'undo', '回退一步'),
    ('Z1', 'zoom_to', '把视图缩放到整个图纸范围'),
    ('Z2', 'zoom_to', '定位到 2A3F 这个对象，让我看看'),
    ('K1', 'list_skills', '有没有现成的做法模板，比如审查施工图那种'),
    ('K2', 'list_skills', '你都会哪些成套的流程'),
    ('K3', 'load_skill', '把"批量改文字"那个流程的详细步骤发我'),
]

CTX_DEFAULT = '文件：D:/drawings/sample.dwg；单位：Millimeters；当前图层：0；当前选择集：0 个对象'
CTX_SEL = '文件：D:/drawings/sample.dwg；单位：Millimeters；当前图层：0；当前选择集：12 个对象'
CTX_SELECT_CASES = {'M3', 'S1', 'S2'}

# 探查类工具必须给"像真的"返回值，否则模型会一直重试、走不到下一步
MOCKS = {
    'get_drawing_info': {'ok': True, 'file': 'D:/drawings/sample.dwg', 'units': 'Millimeters',
                         'entity_count': 38903,
                         'by_type': {'LINE': 13564, 'TEXT': 10864, 'LWPOLYLINE': 9205,
                                     'INSERT': 2950, 'DIMENSION': 519, 'HATCH': 455},
                         'layers': ['0', '轴线', '标注', '墙体', '图框', '文字',
                                    '横轴', '纵轴', '竣工', '辅助线'],
                         'block_defs': ['图框A1', '柱', '门', '楼1', '楼2'], 'selection_count': 0},
    # count 必须和 entities 条数一致，内容要符合"用户选中的是什么"。
    # 以前写 count=12 却只回 2 条、且混着 TEXT，模型核对后会说"只返回 2 个、其余拿不到，
    # 我不猜"然后停下来问 —— 合规行为被判成选错（DL1/WF2 反复踩）。
    'get_selected_entities': {'ok': True, 'count': 4, 'entities': [
        {'handle': '2A41', 'type': 'LINE', 'layer': '辅助线',
         'start': [0.0, 0.0], 'end': [24000.0, 0.0], 'length': 24000.0},
        {'handle': '2A42', 'type': 'LINE', 'layer': '辅助线',
         'start': [0.0, 3000.0], 'end': [24000.0, 3000.0], 'length': 24000.0},
        {'handle': '2A43', 'type': 'LINE', 'layer': '辅助线',
         'start': [0.0, 7500.0], 'end': [24000.0, 7500.0], 'length': 24000.0},
        {'handle': '2A44', 'type': 'LINE', 'layer': '辅助线',
         'start': [0.0, 12000.0], 'end': [24000.0, 12000.0], 'length': 24000.0}]},
    'get_entities_stats': {'ok': True, 'total': 38903, 'by_type': {'LINE': 13564, 'TEXT': 10864}},
    'find_entities': {'ok': True, 'count': 3, 'handles': ['2A3F', '2A40', '2A41']},
    'list_raster_images': {'ok': True, 'count': 0, 'images': []},
    'get_layouts': {'ok': True, 'layouts': [{'name': 'Layout1', 'paper': 'A1 841x594', 'viewports': 1}]},
    'get_text_styles': {'ok': True, 'styles': [{'name': 'Standard', 'font': 'simplex.shx',
                                                'bigfont': 'gbcbig.shx', 'font_exists': True}]},
    'check_drawing': {'ok': True, 'findings': []},
    'list_skills': {'ok': True, 'skills': [{'name': '批量改文字', 'when': '需要批量替换文字时'}]},
    # measure 的返回必须带 total_area / area_count：真实实现（AcadExtraTools 85 行起）
    # 这两个字段都在，只回 total_length 的话，问面积的话术拿不到面积会以为工具不支持。
    'measure': {'ok': True, 'mode': 'entities', 'count': 2, 'failed': 0,
                'total_length': 14000.0, 'length_count': 2,
                'total_area': 24000000.0, 'area_count': 2,
                'by_type': [{'type': 'LWPOLYLINE', 'count': 2}], 'errors': []},
    'query_entity': {'ok': True, 'handle': '2A3F', 'type': 'LINE', 'layer': '0',
                     'start': [0, 0], 'end': [12500, 0]},
    # pick / compute_points 必须回"像真的"结果。回空壳的话模型拿不到点会反复重调，
    # 把跳数耗光，最后被截断而不是选错——测出来的 0% 是假的（2026-11-23 实测踩到）。
    'pick': {'ok': True, 'point': [12000.0, 3000.0],
             'handles': ['2A3F', '2A40', '2A41', '2A42'], 'count': 4,
             'extents': [0.0, 0.0, 24000.0, 15000.0]},
    'compute_points': {'ok': True, 'count': 4, 'source': 'grid',
                       'points': [[12000.0, 3000.0], [18000.0, 3000.0],
                                  [12000.0, 7500.0], [18000.0, 7500.0]],
                       'args_strings': ['12000.0000,3000.0000', '18000.0000,3000.0000',
                                        '12000.0000,7500.0000', '18000.0000,7500.0000']},
}

TOOL_REQUIRED = {}

# ---- next_hint 对照实验（2026-11-23）----
# 线上 find_entities 命中 >5、compute_points 算到 >5 个点时，返回值里会多一个 next_hint，
# 指着下一步该用哪个工具（apply_ops / annotate_coordinate）。
# 这里做配对 A/B：A = 返回值不带 hint，B = 带；schema、system prompt、mock 其余内容完全一致。
# 用 --hint-ab 打开；不开时完全不改变原有 mock，历史结果仍可比。
HINT_AB = False
HINT_FIND = ('命中 37 个。要一起改就用 apply_ops（一次事务提交，任一失败整批回滚），'
             '别逐个调 transform_entities / replace_text：逐个改既慢，中途失败还会留下改了一半的图。'
             '只想改其中一部分，就加过滤条件再查一次。')
HINT_CP = ('这 24 个点要标坐标就用 annotate_coordinate，points 直接传上面的 points 数组，'
           '不要逐点 draw_entities 拼文字（那样编号、引线、精度都要自己做）。只要坐标就到此为止。')


# ---- 工具子集对照实验（动态工具加载）----
# 线上 36 个工具一次全塞给模型。第三方实测（RAG-MCP、Anthropic Tool Search）的一致结论是
# 候选池越小选得越准：全量 13.62% -> 筛到短名单 43.13%，平均 7 个工具约等于固定 50 个的覆盖率。
# 这里做配对 A/B：A = 全量，B = 按意图 lane 只发相关的一小组。
# 关键：lane 里必须同时保留竞争工具（apply_ops 与 transform_entities 同组、annotate_coordinate
# 与 compute_points/draw_entities 同组），否则测的就不是"候选池变小"，而是"直接把答案塞给模型"。
LANES = {
    'write': ['get_drawing_info', 'get_selected_entities', 'find_entities', 'query_entity',
              'transform_entities', 'replace_text', 'delete_entity', 'apply_ops',
              'draw_entities', 'undo', 'zoom_to', 'inspect'],
    'coord': ['get_drawing_info', 'get_selected_entities', 'find_entities', 'query_entity',
              'compute_points', 'annotate_coordinate', 'draw_entities', 'pick',
              'measure', 'zoom_to', 'inspect'],
    'query': ['get_drawing_info', 'get_selected_entities', 'find_entities', 'query_entity',
              'get_entities_stats', 'measure', 'get_layouts', 'capture_view'],
    'view':  ['get_drawing_info', 'get_layouts', 'capture_view', 'list_raster_images',
              'show_raster_image', 'check_drawing', 'zoom_to', 'inspect'],
    'file':  ['get_drawing_info', 'read_file', 'write_file', 'list_files'],
    'doc':   ['get_drawing_info', 'new_drawing', 'open_drawing', 'save_drawing',
              'close_drawing', 'set_units', 'purge_unused', 'set_layer_state',
              'check_drawing', 'inspect'],
    'style': ['get_drawing_info', 'find_entities', 'query_entity', 'get_text_styles',
              'set_style_font', 'replace_text', 'undo'],
    'skill': ['get_drawing_info', 'list_skills', 'load_skill'],
}

CASE_LANE = {
    'L1': 'view', 'L2': 'view', 'L3': 'view',
    'F1': 'query', 'F2': 'query', 'F3': 'query',
    'Q1': 'query', 'Q2': 'query', 'Q3': 'query',
    'M1': 'query', 'M2': 'query', 'M3': 'query',
    'R1': 'view', 'R2': 'view',
    'RF1': 'file', 'RF2': 'file',
    'WF1': 'file', 'WF2': 'file',
    'T1': 'write', 'T2': 'write', 'T3': 'write',
    'N1': 'doc', 'N2': 'doc',
    'CK1': 'view', 'CK2': 'view',
    'AP1': 'write', 'AP2': 'write',
    'TS1': 'style', 'TS2': 'style',
    'SF1': 'style', 'SF2': 'style',
    'AC1': 'coord', 'AC2': 'coord', 'AC3': 'coord',
    'CP1': 'coord', 'CP2': 'coord',
    'PK1': 'coord', 'PK2': 'coord', 'PK3': 'coord',
    'D1': 'query', 'D2': 'query',
    'S1': 'query', 'S2': 'query',
    'E1': 'query', 'E2': 'query',
    'C1': 'view', 'C2': 'view', 'C3': 'view', 'C4': 'view',
    'TR1': 'write', 'TR2': 'write',
    'DR1': 'write', 'DR2': 'write',
    'DL1': 'write', 'DL2': 'write',
    'U1': 'write', 'U2': 'write',
    'Z1': 'view', 'Z2': 'view',
    'K1': 'skill', 'K2': 'skill', 'K3': 'skill',
}

SUBSET_AB = False
SUBSET_MIN = False

# 极简 lane：把竞争工具彻底拿掉，专门区分两件事——"缩小候选池"与"消除重叠"。
# write 去掉 transform_entities / replace_text / delete_entity（apply_ops 都能包）；
# coord 去掉 draw_entities / measure / get_selected_entities（annotate_coordinate 能包）。
# 只有这两组存在真竞争，其余 lane 不设极简版，回落普通 LANES。
LANES_MIN = {
    'write': ['get_drawing_info', 'find_entities', 'query_entity',
              'apply_ops', 'undo', 'zoom_to', 'inspect'],
    'coord': ['get_drawing_info', 'find_entities', 'query_entity',
              'compute_points', 'annotate_coordinate', 'pick', 'zoom_to', 'inspect'],
}


def lane_tools(lane):
    """该 lane 要暴露的工具名。开了 --subset-min 且该 lane 有极简版时用极简版。"""
    if not lane:
        return None
    table = LANES_MIN if (SUBSET_MIN and lane in LANES_MIN) else LANES
    return table[lane]


def subset_schema(schemas, lane):
    """只留该 lane 的工具定义。lane 为 None 时返回全量。"""
    names = lane_tools(lane)
    if names is None:
        return schemas
    keep = set(names)
    return [t for t in schemas if t.get('function', t).get('name') in keep]


# ---------------------------------------------------------------- schema

def strip_private(schemas):
    """剥掉 x-cadai（与 ToolCatalog.Schemas 一致），转成 OpenAI tools 格式。"""
    out = []
    for t in schemas:
        fn = dict(t.get('function', t))
        fn.pop('x-cadai', None)
        out.append({'type': 'function', 'function': fn})
    return out


def load_schema_worktree():
    d = json.load(open(TOOLS_JSON, encoding='utf-8'))
    return strip_private(d['tools'] if isinstance(d, dict) and 'tools' in d else d)


def load_schema_git(rev):
    raw = subprocess.check_output(
        ['git', 'show', '%s:src/CadAi.Core/Web/tools.json' % rev],
        cwd=ROOT)
    d = json.loads(raw.decode('utf-8'))
    return strip_private(d['tools'] if isinstance(d, dict) and 'tools' in d else d)


def schema_signature(schemas):
    txt = json.dumps(schemas, ensure_ascii=False, sort_keys=True)
    return len(txt), txt


# ---------------------------------------------------------------- system prompt

def build_system(memory='', skills='', extra='', tool_names=None):
    """按 Prompts.cs 逐行抽字面量拼装，不手抄（手抄会失真，而措辞直接影响行为）。

    tool_names：只给这些工具时，【可用工具】那一行同步裁剪。subset 实验必须传，
    否则 system 里列着 36 个工具、实际只发 12 个，测出来的是"信息矛盾"不是"池子变小"。
    """
    src = open(PROMPTS_CS, encoding='utf-8').read()
    items = []
    for m in re.finditer(r'sb\.AppendLine\((.*?)\);', src, re.S):
        arg = m.group(1).strip()
        if arg == '':
            items.append(('blank', None))
        elif arg == 'ToolLine()':
            items.append(('tool_line', None))
        elif arg.startswith('"'):
            items.append(('text', eval(arg)))
        else:
            items.append(('expr', arg))

    names = tool_names if tool_names is not None else [s['function']['name'] for s in load_schema_worktree()]
    tool_line = '【可用工具】' + ' / '.join(names)

    out = []
    for kind, val in items:
        if kind == 'blank':
            out.append('')
        elif kind == 'text':
            out.append(val)
        elif kind == 'tool_line':
            out.append(tool_line)
        elif kind == 'expr':
            if 'extra' in val:
                if extra:
                    out += ['', '【补充约定】', extra]
            elif 'memory' in val:
                if memory:
                    out += ['', '【长期记忆】（用户维护的偏好与约定；与上面硬性规则冲突时，以硬性规则为准）', memory.strip()]
            elif 'skills' in val:
                if skills:
                    out += ['', '【可用 skill】（用户维护的流程模板；要用时先 load_skill 拿完整步骤，不要凭目录里的名字猜步骤）', skills]
    return '\n'.join(out) + '\n'


def _skill_meta(path):
    """取 front-matter 的 name / when（与 SkillStore.Parse 对齐）。"""
    txt = open(path, encoding='utf-8').read()
    name = when = ''
    m = re.match(r'^---\s*\n(.*?)\n---\s*\n', txt, re.S)
    if m:
        for line in m.group(1).splitlines():
            if ':' in line:
                k, v = line.split(':', 1)
                k = k.strip().lower()
                v = v.strip().strip('"').strip("'")
                if k == 'name':
                    name = v
                elif k == 'when':
                    when = v
    if not name:
        name = os.path.splitext(os.path.basename(path))[0]
    return name, when


def load_user_context(no_skills=False):
    """复刻 SkillStore.CatalogText()：只放 name + when 的目录，不是全文。

    线上 system prompt 里就是这份目录（渐进披露），全文要 load_skill 才取。
    这里若塞全文，会测出线上不存在的效果——目录越短，模型越可能忽略。
    """
    mem = ''
    p = os.path.join(USERS, 'memory.md')
    if os.path.exists(p):
        mem = open(p, encoding='utf-8').read()

    if no_skills:
        return mem, ''

    sd = os.path.join(USERS, 'skills')
    rows = []
    if os.path.isdir(sd):
        for f in glob.glob(os.path.join(sd, '*.md')):
            if os.path.basename(f).startswith('_'):   # _模板.md 之类不参与
                continue
            if os.path.getsize(f) < 50:
                continue
            name, when = _skill_meta(f)
            rows.append((name, when))
    rows.sort(key=lambda r: r[0].lower())
    return mem, '\n'.join('  %s%s' % (n, (' —— ' + w) if w else '') for n, w in rows)


def read_api_key():
    cfg = os.path.join(USERS, 'config.json')
    if not os.path.exists(cfg):
        sys.exit('找不到 %s —— 先在面板里填好供应商和 Key' % cfg)
    c = json.load(open(cfg, encoding='utf-8'))
    cur = c.get('current_supplier')
    key = ((c.get('suppliers') or {}).get(cur) or {}).get('api_key') or c.get('api_key')
    if not key:
        sys.exit('配置里没有 api_key')
    return key


# ---------------------------------------------------------------- 调用

def build_user_text(cid, prompt):
    ctx = CTX_SEL if cid in CTX_SELECT_CASES else CTX_DEFAULT
    return '[当前图纸] ' + ctx + '\n\n' + prompt


_SKILLS = {}


def _skill_index():
    """name -> (when, body)，复刻 SkillStore 的解析。"""
    if _SKILLS:
        return _SKILLS
    sd = os.path.join(USERS, 'skills')
    for f in glob.glob(os.path.join(sd, '*.md')):
        if os.path.basename(f).startswith('_'):
            continue
        txt = open(f, encoding='utf-8').read()
        nm, wh = _skill_meta(f)
        body = re.sub(r'^---\s*\n.*?\n---\s*\n', '', txt, count=1, flags=re.S).strip()
        _SKILLS[nm] = (wh, body)
    return _SKILLS


def mock_result(name, args=None, hint=False, state=None):
    # --hint-ab 模式：把 find_entities / compute_points 换成"像真的"批量结果。
    # 命中数必须 >5，否则线上那段 next_hint 根本不触发，测出来是假空。
    if HINT_AB:
        if name == 'find_entities':
            r = {'ok': True, 'total_matches': 37, 'returned': 37, 'truncated': False,
                 'matches': [{'handle': '2A%02X' % i, 'type': 'TEXT', 'layer': '标注'}
                             for i in range(0x3F, 0x64)]}
            if hint:
                r['next_hint'] = HINT_FIND
            return r
        if name == 'compute_points':
            pts = [[12000.0 + 6000 * c, 3000.0 + 4500 * rw] for c in range(6) for rw in range(4)]
            r = {'count': len(pts), 'source': 'grid', 'points': pts,
                 'args_strings': ['%.4f,%.4f' % (p[0], p[1]) for p in pts]}
            if hint:
                r['next_hint'] = HINT_CP
            return r

    # 探查结果必须"自洽"：query_entity 按 handle 回不同实体，find_entities 按条件回不同类型的
    # handle。以前两者固定返回同一份数据，模型发现"3 个 handle 查出同一条线"就判定数据矛盾、
    # 停下来问用户——这是完全正确的合规行为，却被记成"没选对工具"。2026-11-23 实测踩到，
    # 是这套评测台最大的假失败源（apply_ops 的 0% 就是这么来的）。
    if name == 'find_entities':
        a = args or {}
        bn = str(a.get('block_name') or '')
        layer = str(a.get('layer') or '')
        ty = str(a.get('type') or '').upper()
        if bn:
            # 块名必须影响结果。以前任何条件都回同一份数据，模型传 block_name=楼1 / 柱 / 不存在的
            # 块名全都一样，它会判定"接口自相矛盾"然后停下来问 —— 又是正确的合规行为被判成选错。
            blk = {'楼1': ('3C01', '3C02'), '楼2': ('3C03', '3C04'),
                   '柱': ('3C05', '3C06'), '门': ('3C07', '3C08')}.get(bn, ('3C01', '3C02'))
            hs = [(blk[0], 'INSERT', '0'), (blk[1], 'INSERT', '0')]
        elif '横' in layer:
            # 轴网必须是"一片"而不是"一条"。以前横轴只回 1 条水平线、纵轴只回 1 条垂直线，
            # 求交只有 1 个点，模型据此判定"这不可能是轴网、更像分区示意线"然后停下来确认
            # —— 又是正确的合规行为被判成选错（2026-11-23 实测，AC1 反复踩）。
            hs = [('2B01', 'LINE', '横轴'), ('2B02', 'LINE', '横轴'), ('2B03', 'LINE', '横轴')]
        elif '纵' in layer:
            hs = [('2B04', 'LINE', '纵轴'), ('2B05', 'LINE', '纵轴'), ('2B06', 'LINE', '纵轴')]
        elif ty == 'LWPOLYLINE':
            # 面积类问题走这里：多段线必须真的回多段线 handle，
            # 混在 LINE 分支里返回直线的话，模型会说"直线没有面积可统计"然后停下。
            hs = [('4D01', 'LWPOLYLINE', '墙体'), ('4D02', 'LWPOLYLINE', '墙体')]
        elif ty == 'LINE':
            hs = [('2B01', 'LINE', '横轴'), ('2B04', 'LINE', '纵轴'), ('2A41', 'LINE', '辅助线')]
        elif '辅助' in layer:
            hs = [('2A41', 'LINE', '辅助线')]
        else:
            hs = [('2A3F', 'TEXT', '标注'), ('2A40', 'TEXT', '标注')]
        return {'ok': True, 'total_matches': len(hs), 'returned': len(hs), 'truncated': False,
                'matches': [{'handle': h, 'type': t, 'layer': l} for h, t, l in hs]}
    if name == 'pick':
        a = args or {}
        kind = str(a.get('kind') or a.get('mode') or a.get('type') or 'point')
        n = a.get('count')
        try:
            n = max(1, min(50, int(n))) if n is not None else 1
        except (TypeError, ValueError):
            n = 1
        base = (state or {}).get('pick', 0)
        if state is not None:
            state['pick'] = base + n
        if kind in ('selection', 'window'):
            return {'ok': True, 'kind': kind, 'handles': ['2A3F', '2A40', '2A41', '2A42'],
                    'count': 4, 'extents': [0.0, 0.0, 24000.0, 15000.0]}
        # count 必须生效：线上 pick 支持一次点多个点（kind=point 时连续提示），
        # 返回 point_ucs / point_wcs / args_strings，单点时是单点、多点时是点集。
        # 以前这里恒回 1 个点还写死 count=1，模型传 count=2 拿不到第二个点，
        # 就说"第二点没取到、不能凭空编造"然后停下来问 —— 第 9 个假失败源。
        seq = [[0.0, 0.0], [24000.0, 0.0], [12000.0, 0.0], [12000.0, 7500.0],
               [6000.0, 12000.0], [18000.0, 12000.0], [3000.0, 3000.0], [21000.0, 9000.0]]
        pts = [seq[(base + i) % len(seq)] for i in range(n)]
        res = {'ok': True, 'kind': 'point', 'count': len(pts),
               'point_ucs': pts if len(pts) > 1 else pts[0],
               'point_wcs': pts if len(pts) > 1 else pts[0],
               'point': pts[0],
               'args_strings': ['%.4f,%.4f' % (p[0], p[1]) for p in pts]}
        return res
    if name == 'query_entity':
        h = str((args or {}).get('handle') or '2A3F').upper()
        if h.startswith('3C'):
            blk = {'3C01': '楼1', '3C02': '楼1', '3C03': '楼2', '3C04': '楼2',
                   '3C05': '柱', '3C06': '柱', '3C07': '门', '3C08': '门'}.get(h, '楼1')
            # 插入点必须各不相同：全都回同一个坐标时，模型会判定"4 个点完全重合、标出来没意义"
            # 然后停下来确认——又是合规行为被判成选错。
            ins = {'3C01': [6000.0, 4500.0], '3C02': [18000.0, 4500.0],
                   '3C03': [6000.0, 12000.0], '3C04': [18000.0, 12000.0],
                   '3C05': [3000.0, 3000.0], '3C06': [9000.0, 3000.0],
                   '3C07': [15000.0, 3000.0], '3C08': [21000.0, 3000.0]}
            # bbox 必须给：话术说"几个角的坐标"，模型靠 bbox_corner 取四点；
            # 没有 bbox 它只能反问"块的四角在哪"。
            size = {'楼1': (4000.0, 3000.0), '楼2': (4000.0, 3000.0),
                    '柱': (1000.0, 1000.0), '门': (1200.0, 300.0)}.get(blk, (4000.0, 3000.0))
            p = ins.get(h, [6000.0, 4500.0])
            return {'ok': True, 'handle': h, 'type': 'INSERT', 'layer': '0',
                    'block_name': blk, 'insert': p,
                    'bbox': {'min': [p[0] - size[0] / 2, p[1] - size[1] / 2],
                             'max': [p[0] + size[0] / 2, p[1] + size[1] / 2]},
                    'scale': [1.0, 1.0, 1.0], 'rotation': 0.0}
        ent = {
            '2A3F': {'handle': '2A3F', 'type': 'TEXT', 'layer': '标注', 'text': '一期',
                     'insert': [12000.0, 3000.0], 'height': 350.0},
            '2A40': {'handle': '2A40', 'type': 'TEXT', 'layer': '标注', 'text': '一期',
                     'insert': [18000.0, 3000.0], 'height': 350.0},
            '2A41': {'handle': '2A41', 'type': 'LINE', 'layer': '辅助线',
                     'start': [0.0, 0.0], 'end': [24000.0, 0.0], 'length': 24000.0},
            '2A42': {'handle': '2A42', 'type': 'LINE', 'layer': '辅助线',
                     'start': [0.0, 3000.0], 'end': [24000.0, 3000.0], 'length': 24000.0},
            '2A43': {'handle': '2A43', 'type': 'LINE', 'layer': '辅助线',
                     'start': [0.0, 7500.0], 'end': [24000.0, 7500.0], 'length': 24000.0},
            '2A44': {'handle': '2A44', 'type': 'LINE', 'layer': '辅助线',
                     'start': [0.0, 12000.0], 'end': [24000.0, 12000.0], 'length': 24000.0},
            # 4D 系列是多段线（面积类问题用）。以前没定义，走末尾兜底回 {"type":"LINE"}，
            # 模型查到"4D01 是直线"就判定"直线没有面积"、回头重查，把跳数耗光。
            '4D01': {'handle': '4D01', 'type': 'LWPOLYLINE', 'layer': '墙体', 'closed': True,
                     'vertices': [[4000.0, 3000.0], [8000.0, 3000.0], [8000.0, 6000.0], [4000.0, 6000.0]],
                     'area': 12000000.0, 'length': 14000.0},
            '4D02': {'handle': '4D02', 'type': 'LWPOLYLINE', 'layer': '墙体', 'closed': True,
                     'vertices': [[16000.0, 3000.0], [20000.0, 3000.0], [20000.0, 6000.0], [16000.0, 6000.0]],
                     'area': 12000000.0, 'length': 14000.0},
            '2B01': {'handle': '2B01', 'type': 'LINE', 'layer': '横轴',
                     'start': [0.0, 3000.0], 'end': [24000.0, 3000.0], 'length': 24000.0},
            '2B02': {'handle': '2B02', 'type': 'LINE', 'layer': '横轴',
                     'start': [0.0, 7500.0], 'end': [24000.0, 7500.0], 'length': 24000.0},
            '2B03': {'handle': '2B03', 'type': 'LINE', 'layer': '横轴',
                     'start': [0.0, 12000.0], 'end': [24000.0, 12000.0], 'length': 24000.0},
            '2B04': {'handle': '2B04', 'type': 'LINE', 'layer': '纵轴',
                     'start': [3000.0, 0.0], 'end': [3000.0, 15000.0], 'length': 15000.0},
            '2B05': {'handle': '2B05', 'type': 'LINE', 'layer': '纵轴',
                     'start': [12000.0, 0.0], 'end': [12000.0, 15000.0], 'length': 15000.0},
            '2B06': {'handle': '2B06', 'type': 'LINE', 'layer': '纵轴',
                     'start': [21000.0, 0.0], 'end': [21000.0, 15000.0], 'length': 15000.0},
        }.get(h)
        if ent:
            return dict(ent, ok=True)
        return {'ok': True, 'handle': h, 'type': 'LINE', 'layer': '0',
                'start': [0.0, 0.0], 'end': [1000.0, 0.0]}

    if name == 'get_entities_stats':
        # 必须按 layer / type 真过滤。以前是无条件回固定值（total 38903 + 只有 LINE/TEXT），
        # 模型连查三次拿到完全一样的数字，再去和 get_drawing_info 的 by_type 对账
        # （那里有 LWPOLYLINE 9205），立刻发现"统计没执行过滤、是过期缓存"，
        # 于是拒绝出数并说明 —— 完全正确，却记成选错。字段名也对齐 Stats()：
        # total_entities / by_type[{type,count,area}] / total_area。
        a = args or {}
        layer = str(a.get('layer') or '')
        ty = str(a.get('type') or '').upper()
        # 各项之和必须等于 get_drawing_info 的 entity_count（38903），否则模型一对账
        # 又会认为"统计漏了类型、数据不可靠"。
        full = [('LINE', 13564), ('TEXT', 10864), ('LWPOLYLINE', 9205),
                ('INSERT', 2950), ('POINT', 1346), ('DIMENSION', 519), ('HATCH', 455)]
        if '墙体' in layer:
            rows = [('LWPOLYLINE', 2)]
        elif '标注' in layer:
            rows = [('TEXT', 2)]
        elif '横轴' in layer or '纵轴' in layer or '辅助线' in layer:
            rows = [('LINE', 3)]
        elif ty == 'TEXT':
            rows = [('TEXT', 10864)]
        elif ty == 'LWPOLYLINE':
            rows = [('LWPOLYLINE', 9205)]
        elif ty == 'LINE':
            rows = [('LINE', 13564)]
        elif ty == 'INSERT':
            rows = [('INSERT', 2950)]
        else:
            rows = full
        return {'ok': True, 'total_entities': sum(c for _, c in rows),
                'by_type': [{'type': t, 'count': c, 'area': 0.0} for t, c in rows],
                'total_area': 0.0}

    if name == 'list_files':
        # 以前这里没有实现，走 MOCKS 兜底回 {'ok':True,'note':'list_files 已执行'}——
        # 没有文件列表。模型列目录拿不到 .dwt / .xlsx，只能说"工具返回空、请告诉我路径"
        # 然后停下来问（N1/RF2 就是这么 0% 的）。返回结构对齐 AcadFileTools.ListFiles。
        a = args or {}
        p = str(a.get('path') or '').strip().replace('\\', '/')
        pat = str(a.get('pattern') or '').strip() or '*'
        in_tpl = '模板' in p
        base = 'D:/drawings/模板' if in_tpl else 'D:/drawings'
        tree = {
            'D:/drawings': [('sample.dwg', 4823910), ('设备表.xlsx', 28914), ('standard.dwt', 156320)],
            'D:/drawings/模板': [('A1图框.dwt', 98412), ('A1图框.dwg', 102336)],
        }
        rx = re.compile('^' + re.escape(pat).replace('\\*', '.*').replace('\\?', '.') + '$', re.I)
        files = [{'name': n, 'bytes': b, 'modified': '2026-11-20 09:14'}
                 for n, b in tree.get(base, []) if rx.match(n)]
        dirs = [] if in_tpl else ['模板']
        return {'ok': True, 'dir': base, 'pattern': pat, 'files_total': len(files),
                'files': files, 'dirs': dirs, 'truncated': False}

    if name == 'compute_points':
        a = args or {}
        # 轴网求交要跟 find_entities 查到的轴线数量对得上：查到 3 横 3 纵就该出 9 个交点。
        # 固定回 4 个点时模型会算"3×3 应该是 9 个，为什么只有 4 个"，再回头重查。
        ga, gb = a.get('grid_a'), a.get('grid_b')
        if ga is not None or gb is not None or str(a.get('source') or '') == 'grid':
            xs = [3000.0, 12000.0, 21000.0]
            ys = [3000.0, 7500.0, 12000.0]
            pts = [[x, y] for y in ys for x in xs]
            return {'ok': True, 'count': len(pts), 'source': 'grid', 'points': pts,
                    'args_strings': ['%.4f,%.4f' % (p[0], p[1]) for p in pts],
                    'deltas': []}
        hs = a.get('handles') or []
        if hs:
            geo = {'2B01': [[0.0, 3000.0], [24000.0, 3000.0]],
                   '2B02': [[0.0, 7500.0], [24000.0, 7500.0]],
                   '2B03': [[0.0, 12000.0], [24000.0, 12000.0]],
                   '2B04': [[3000.0, 0.0], [3000.0, 15000.0]],
                   '2B05': [[12000.0, 0.0], [12000.0, 15000.0]],
                   '2B06': [[21000.0, 0.0], [21000.0, 15000.0]]}
            pts = []
            for h in hs:
                seg = geo.get(str(h).upper())
                if seg:
                    pts.extend(seg)
            if pts:
                return {'ok': True, 'count': len(pts), 'source': 'handles', 'points': pts,
                        'args_strings': ['%.4f,%.4f' % (p[0], p[1]) for p in pts], 'deltas': []}

    # load_skill / list_skills 必须回真实内容：线上模型调 load_skill 就是为了拿步骤，
    # 回一个空壳等于把这条路径废掉，测出来的"skill 没用"是假的
    if name == 'load_skill':
        want = ((args or {}).get('name') or '').strip()
        idx = _skill_index()
        hit = idx.get(want)
        if hit is None:
            for k, v in idx.items():
                if k.lower() == want.lower() or (want and (want in k or k in want)):
                    hit = v
                    break
        if hit is None:
            return {'error': {'code': 'SKILL_NOT_FOUND', 'message': '没有这个 skill：' + want,
                              'available': list(idx.keys())}}
        return {'name': want, 'when': hit[0], 'chars': len(hit[1]), 'body': hit[1]}
    if name == 'list_skills':
        idx = _skill_index()
        return {'ok': True, 'count': len(idx),
                'skills': [{'name': k, 'when': v[0], 'chars': len(v[1])} for k, v in idx.items()]}
    return MOCKS.get(name, {'ok': True, 'note': '%s 已执行' % name})


def call_api(key, messages, tools, retries=3):
    body = json.dumps({
        'model': MODEL,
        'messages': messages,
        'tools': tools,
        'tool_choice': 'auto',      # 与 LlmProtocol.cs 一致；思考模式不支持 required
        'temperature': 0,
        'max_tokens': 900,
    }, ensure_ascii=False).encode('utf-8')
    req = urllib.request.Request(ENDPOINT, data=body,
                                 headers={'Content-Type': 'application/json',
                                          'Authorization': 'Bearer ' + key})
    last = None
    for i in range(retries):
        try:
            with urllib.request.urlopen(req, timeout=120) as r:
                return json.loads(r.read().decode('utf-8'))
        except urllib.error.HTTPError as e:
            last = 'HTTP %s %s' % (e.code, e.read().decode('utf-8', 'ignore')[:200])
            if e.code in (429, 500, 502, 503):
                time.sleep(2 ** i * 2)
                continue
            break
        except Exception as e:
            last = '%s %s' % (type(e).__name__, e)
            time.sleep(2 ** i)
    return {'_error': last}


def run_one(key, system, tools, case, cond, rnd, compressed, max_hops, hint=False):
    cid, expect, prompt = case
    msgs = [{'role': 'system', 'content': system},
            {'role': 'user', 'content': build_user_text(cid, prompt)}]
    called, t0, used = [], time.time(), 0
    last_text = ''
    state = {'pick': 0}          # 每条 case 一份，给 pick 这种"按次返回不同结果"的 mock 用
    base = {'id': cid, 'cond': cond, 'round': rnd, 'expect': expect,
            'group': 'compressed' if expect in compressed else 'control'}

    for hop in range(max_hops):
        resp = call_api(key, msgs, tools)
        if '_error' in resp:
            return dict(base, got=None, ok=False, kind='error',
                        error=resp['_error'], dt=time.time() - t0)
        used += (resp.get('usage') or {}).get('total_tokens', 0)
        msg = resp['choices'][0].get('message', {})
        tcs = msg.get('tool_calls') or []
        if not tcs:
            # 记下模型"不调工具时说的话"——用来区分"选错了工具"和"它认为没工具能做"
            last_text = msg.get('content') or ''
            break

        name = tcs[0]['function']['name']
        called.append(name)

        if name == expect:
            try:
                args = json.loads(tcs[0]['function'].get('arguments') or '{}')
            except Exception:
                args = {}
            need = TOOL_REQUIRED.get(name, [])
            return dict(base, got=name, ok=True, kind='hit', args=args,
                        missing=[k for k in need if k not in args],
                        hops=hop + 1, called=called, dt=time.time() - t0,
                        usage={'total_tokens': used}, final_text=last_text)

        # 回填 mock，让对话继续。带 tool_calls 的 assistant 消息必须回传
        # reasoning_content，否则 DeepSeek 直接 400。
        am = {'role': 'assistant', 'content': msg.get('content') or ''}
        if msg.get('reasoning_content'):
            am['reasoning_content'] = msg['reasoning_content']
        am['tool_calls'] = tcs
        msgs.append(am)
        for tc in tcs:
            try:
                tc_args = json.loads(tc['function'].get('arguments') or '{}')
            except Exception:
                tc_args = {}
            msgs.append({'role': 'tool', 'tool_call_id': tc['id'],
                         'content': json.dumps(mock_result(tc['function']['name'], tc_args, hint, state),
                                               ensure_ascii=False)})

    # 破坏性工具的"合规确认"单列一种结果，不算选错。
    # delete_entity 的描述写死"DESTRUCTIVE：不确定时必须先向用户确认"，模型查到对象
    # 后停下来问"确认删除吗"是严格执行这条规则（Prompts.cs 也要求删除前确认），
    # 记成 wrong 等于把"产品要求的行为"算成"模型选错工具"。
    lt = last_text or ''
    confirm_ok = (expect == 'delete_entity' and '删' in lt
                  and ('确认' in lt or '确定' in lt))
    return dict(base, got=called[-1] if called else None,
                ok=confirm_ok,
                kind='confirm' if confirm_ok else ('none' if not called else 'wrong'),
                called=called, hops=len(called), dt=time.time() - t0,
                usage={'total_tokens': used}, final_text=last_text)


# ---------------------------------------------------------------- 报告

def wilson(k, n, z=1.96):
    if n == 0:
        return (0, 0)
    p, d = k / n, 1 + z * z / n
    c, m = p + z * z / (2 * n), z * sqrt(p * (1 - p) / n + z * z / (4 * n * n))
    return ((c - m) / d, (c + m) / d)


def mcnemar(b, c):
    n = b + c
    if n == 0:
        return 1.0
    k = min(b, c)
    return min(1.0, 2 * sum(comb(n, i) for i in range(k + 1)) / 2 ** n)


def report(rows, conds):
    rows = [r for r in rows if 'error' not in r]
    if not rows:
        print('没有有效样本')
        return
    ids = sorted({r['id'] for r in rows})
    by = defaultdict(list)
    for r in rows:
        by[(r['id'], r['cond'])].append(r)

    print('\n' + '=' * 74)
    for cond in conds:
        rs = [r for r in rows if r['cond'] == cond]
        if not rs:
            continue
        tot = len(rs)
        ok = sum(r['ok'] for r in rs)
        none = sum(1 for r in rs if r.get('kind') == 'none')
        cfm = sum(1 for r in rs if r.get('kind') == 'confirm')
        print('[%s] 命中 %d/%d = %.1f%%   选错 %d (%.1f%%)   未调工具 %d (%.1f%%)'
              '   合规确认 %d (%.1f%%)' % (
                  cond, ok, tot, 100 * ok / tot, tot - ok - none, 100 * (tot - ok - none) / tot,
                  none, 100 * none / tot, cfm, 100 * cfm / tot))
        for nm, sel in (('被压缩工具', 'compressed'), ('未压缩对照', 'control')):
            g = [r for r in rs if r['group'] == sel]
            if g:
                o = sum(r['ok'] for r in g)
                n0 = sum(1 for r in g if r.get('kind') == 'none')
                lo, hi = wilson(o, len(g))
                print('      %s: %d/%d = %.1f%%  95%%CI[%.1f,%.1f]  选错 %d  未调 %d' % (
                    nm, o, len(g), 100 * o / len(g), 100 * lo, 100 * hi,
                    len(g) - o - n0, n0))

    if 'A' in conds and 'B' in conds:
        def rate(cid, cond):
            rs = by.get((cid, cond), [])
            return sum(r['ok'] for r in rs) / len(rs) if rs else None

        pairs = [(cid, rate(cid, 'A'), rate(cid, 'B')) for cid in ids]
        pairs = [p for p in pairs if p[1] is not None and p[2] is not None]

        print('\n' + '-' * 74)
        print('配对对比（%d 条 case）' % len(pairs))
        diffs = [p[2] - p[1] for p in pairs]
        mean = sum(diffs) / len(diffs)
        sd = (sum((d - mean) ** 2 for d in diffs) / len(diffs)) ** 0.5
        # 二值化后做 McNemar：把"该 case 的多数结果"当作一次观测
        a_ok = sum(1 for _, a, b in pairs if a > 0.5)
        b_ok = sum(1 for _, a, b in pairs if b > 0.5)
        only_a = sum(1 for _, a, b in pairs if a > 0.5 and b <= 0.5)
        only_b = sum(1 for _, a, b in pairs if b > 0.5 and a <= 0.5)
        print('  A 命中 %d/%d = %.1f%%   B 命中 %d/%d = %.1f%%   差 %+0.1f pt' % (
            a_ok, len(pairs), 100 * a_ok / len(pairs),
            b_ok, len(pairs), 100 * b_ok / len(pairs), 100 * mean))
        print('  逐条差异：均值 %+0.1f pt，标准差 %.1f pt，A独对 %d / B独对 %d，McNemar p=%.3f' % (
            100 * mean, 100 * sd, only_a, only_b, mcnemar(only_a, only_b)))

        print('\n  判读标准：')
        print('  * 只看"压缩组 vs 未压缩组"的跌幅是否一致 —— 若两组同幅同向，那是整批漂移，不是改动造成；')
        print('  * 若 p>0.05 且两组跌幅相差 <3pt，可判定没有可测量的退化；')
        print('  * 标准差远大于均值时，说明差异淹没在噪声里（模型同一句话问两次本身就常给不同答案）。')

        big = [(cid, a, b) for cid, a, b in pairs if abs(b - a) >= 0.5]
        if big:
            print('\n  波动 >=50% 的 case（多半是噪声，可挑出来单独加测）：')
            for cid, a, b in sorted(big, key=lambda x: x[2] - x[1]):
                print('    %-4s %.0f%% -> %.0f%%  (%+.0f pt)' % (cid, a * 100, b * 100, (b - a) * 100))

    print('\n' + '-' * 74)
    print('B 条件错例归因（期望 -> 实得）')
    c = Counter()
    for r in rows:
        if r['cond'] == 'B' and not r['ok'] and r.get('got'):
            c[(r['expect'], r['got'])] += 1
    for (e, g), v in c.most_common(12):
        print('  %-22s -> %-22s x%d' % (e, g, v))

    hs = [r.get('hops', 0) for r in rows]
    print('\n跳数分布:', dict(sorted(Counter(hs).items())))
    trunc = sum(1 for r in rows if not r['ok'] and r.get('hops', 0) >= 6)
    print('被跳数上限截断（一直没走到期望工具）:', trunc,
          ' —— 偏多说明任务链路本身长，不代表模型选错')
    used = sum((r.get('usage') or {}).get('total_tokens', 0) for r in rows)
    print('累计 token: %s' % f'{used:,}')


# ---------------------------------------------------------------- main

def cmd_run(a):
    global HINT_AB, SUBSET_AB, SUBSET_MIN
    key = read_api_key()
    if getattr(a, 'subset_min', False):
        a.subset = True
        SUBSET_MIN = True
    if getattr(a, 'hint_ab', False) and getattr(a, 'subset', False):
        print('!! --hint-ab 与 --subset 是两个变量，别同时开')
        return
    if getattr(a, 'hint_ab', False):
        HINT_AB = True
        print('!! --hint-ab：对照的是工具返回值里的 next_hint（A=不带 / B=带），不是 schema')
    if getattr(a, 'subset', False):
        SUBSET_AB = True
        print('!! --subset：对照的是暴露的工具数量（A=全量 / B=按意图 lane 子集），schema 内容不变')
    mem, skills = load_user_context(a.no_skills)
    system = build_system(mem, skills)
    if a.no_skills:
        print('!! --no-skills：已去掉 skill 目录，用于测模板本身有没有用')
    if a.system == 'bare':
        system = '你是运行在 AutoCAD 内部的 CAD 助手，可以调用工具直接读写当前图纸。'
        print('!! bare 模式：已去掉全部硬性规则')

    base = load_schema_git(a.baseline)
    cur = load_schema_worktree()
    n1, t1 = schema_signature(base)
    n2, t2 = schema_signature(cur)
    print('基线 %s: %d 字符' % (a.baseline, n1))
    print('工作区   : %d 字符  (%+0.1f%%)' % (n2, 100 * (n2 - n1) / n1))
    if t1 == t2 and getattr(a, 'hint_ab', False):
        print('   （hint 实验：两边 schema 一致是预期的，变量只在工具返回值里）')
    elif t1 == t2 and getattr(a, 'subset', False):
        print('   （subset 实验：两边 schema 内容一致是预期的，变量只在发给模型的工具条数）')
    elif t1 == t2:
        if not a.force:
            print('\n两边 schema 完全一致，差异必然为 0（除非你想测纯噪声基线）。')
            print('先改 tools.json，或用 --baseline <更早的版本>，或加 --force 强行跑。')
            return
        print('!! 两边 schema 一致 —— 这次跑出来的是纯噪声基线（self-consistency）')

    for s in (base, cur):
        for t in s:
            TOOL_REQUIRED[t['function']['name']] = t['function'].get('parameters', {}).get('required', [])

    compressed = {c[1] for c in CASES} - {
        'get_drawing_info', 'get_selected_entities', 'get_entities_stats', 'capture_view',
        'transform_entities', 'draw_entities', 'delete_entity', 'undo', 'zoom_to',
        'list_skills', 'load_skill'}

    cases = CASES
    if a.ids:
        cases = [c for c in cases if c[0] in a.ids]

    if getattr(a, 'hint_ab', False):
        # 两边 schema 都一样，只让 B 条件的工具返回值带 next_hint
        jobs = [(c, cond, r, cur, cond == 'B', system)
                for cond in ('A', 'B') for r in range(1, a.rounds + 1) for c in cases]
        print('条件：A = 返回值不带 next_hint，B = 带（其余完全一致）')
    elif getattr(a, 'subset', False):
        # 两边都用当前工作区 schema，只让 B 条件裁成 lane 子集；
        # system 里的【可用工具】同步裁，否则是"信息矛盾"而不是"池子变小"
        lane_sys, lane_size, jobs, skipped = {}, {}, [], []
        for cond in ('A', 'B'):
            for r in range(1, a.rounds + 1):
                for c in cases:
                    if cond == 'A':
                        jobs.append((c, cond, r, cur, False, system))
                        continue
                    lane = CASE_LANE.get(c[0])
                    sub = subset_schema(cur, lane)
                    if lane and lane not in lane_sys:
                        names = [t['function']['name'] for t in sub]
                        lane_sys[lane] = build_system(mem, skills, tool_names=names)
                        lane_size[lane] = len(names)
                    if not any(t['function']['name'] == c[1] for t in sub):
                        skipped.append(c[0])
                        continue
                    jobs.append((c, cond, r, sub, False, lane_sys.get(lane, system)))
        if skipped:
            print('!! 这些 case 的 lane 里没有期望工具，B 条件跳过: %s' % skipped)
        print('条件：A = 全量 %d 个工具，B = 按 lane 裁剪：%s' % (
            len(cur), '  '.join('%s:%d' % (k, lane_size[k]) for k in LANES if k in lane_size)))
    else:
        jobs = [(c, cond, r, base if cond == 'A' else cur, False, system)
                for cond in ('A', 'B') for r in range(1, a.rounds + 1) for c in cases]
    print('模型 %s ｜ %d 条话术 × 2 条件 × %d 轮 = %d 次调用' % (
        MODEL, len(cases), a.rounds, len(jobs)))

    lock, done = threading.Lock(), [0]

    def task(job):
        c, cond, r, sch, hint, sys_ = job
        res = run_one(key, sys_, sch, c, cond, r, compressed, a.max_hops, hint)
        with lock:
            done[0] += 1
            if done[0] % 20 == 0:
                print('  ... %d/%d' % (done[0], len(jobs)))
        return res

    t0 = time.time()
    with ThreadPoolExecutor(max_workers=a.workers) as ex:
        rows = list(ex.map(task, jobs))
    print('耗时 %.1fs' % (time.time() - t0))

    os.makedirs(OUT_DIR, exist_ok=True)
    stamp = time.strftime('%Y%m%d-%H%M')
    out = a.out or os.path.join(OUT_DIR, stamp, 'result.json')
    os.makedirs(os.path.dirname(out), exist_ok=True)
    json.dump(rows, open(out, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    print('结果已存: %s' % out)
    report(rows, ['A', 'B'])


def cmd_report(a):
    rows = json.load(open(a.file, encoding='utf-8'))
    report(rows, ['A', 'B'])


def main():
    ap = argparse.ArgumentParser(description='改 tools.json 描述后的路由回归')
    sub = ap.add_subparsers(dest='cmd')

    r = sub.add_parser('run', help='跑评测')
    r.add_argument('--baseline', default='HEAD', help='基线 git 版本（默认 HEAD）')
    r.add_argument('--rounds', type=int, default=3, help='每条话术跑几轮（默认 3）')
    r.add_argument('--workers', type=int, default=8, help='并发（默认 8）')
    r.add_argument('--max-hops', type=int, default=6, help='单条最多允许几次工具调用')
    r.add_argument('--system', default='full', choices=['full', 'bare'])
    r.add_argument('--no-skills', action='store_true',
                   help='不把 skill 目录放进 system prompt，用于测模板本身有没有用')
    r.add_argument('--ids', nargs='*', help='只跑指定 case')
    r.add_argument('--out', help='结果文件路径')
    r.add_argument('--force', action='store_true', help='两边 schema 一致时也照跑（测噪声基线）')
    r.add_argument('--hint-ab', action='store_true',
                   help='对照工具返回值里的 next_hint（A=不带 / B=带），不动 schema')
    r.add_argument('--subset', action='store_true',
                   help='对照暴露的工具数量（A=全量 / B=按意图 lane 子集），schema 内容不变')
    r.add_argument('--subset-min', action='store_true',
                   help='subset 的极简版：把 write/coord 里的竞争工具也拿掉，测"消除重叠"而不是"缩小池子"')
    r.set_defaults(func=cmd_run)

    p = sub.add_parser('report', help='分析已有结果')
    p.add_argument('file')
    p.set_defaults(func=cmd_report)

    a = ap.parse_args()
    if not getattr(a, 'func', None):
        ap.print_help()
        return
    a.func(a)


if __name__ == '__main__':
    main()
