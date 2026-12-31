using WeChatTools.Models;

namespace WeChatTools.Services;

public static class ToolCatalog
{
    private static readonly HashSet<string> ImplementedToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat-search", "chat-export", "chat-analysis", "chat-backup", "chat-restore", "chat-import", "anti-recall", "dat-image",
        "multi-open", "account-switch", "process-manager", "env-check",
        "silk-audio", "dat-video", "emoji-extract", "file-organizer",
        "cache-clean", "big-file", "dup-file", "data-migrate",
        "db-decrypt", "key-extract", "qr-tool", "link-convert", "timestamp",
    };

    public static bool IsImplemented(string toolId) => ImplementedToolIds.Contains(toolId);

    public static IReadOnlyList<ToolCategory> Categories { get; } =
    [
        new("account", "账号与多开", "多开、切换与管理微信客户端", "green", "i-layers"),
        new("chat", "聊天记录", "备份、导出、分析与检索聊天数据", "blue", "i-message"),
        new("media", "文件与媒体", "解密图片视频、转换语音、提取表情", "violet", "i-image"),
        new("clean", "清理与维护", "释放磁盘空间，整理与迁移数据目录", "amber", "i-broom"),
        new("data", "数据库与安全", "解密本地数据库，提取密钥", "rose", "i-database"),
        new("utility", "实用工具", "二维码、链接与时间戳等小工具", "cyan", "i-wrench"),
    ];

    public static IReadOnlyList<ToolDefinition> Tools { get; } =
    [
        // ───────────── 账号与多开 ─────────────
        new(
            Id: "multi-open",
            Name: "微信多开",
            Summary: "连续快速启动多个微信客户端进程，工作号与生活号分开登录",
            Description: "按设定的实例数量与启动间隔连续启动多个微信客户端进程；多开前建议先完全退出已登录的微信，实际能否同时登录取决于当前微信版本。",
            CategoryId: "account",
            Icon: "i-copy",
            Tags: ["多开", "账号"],
            Hot: true,
            Featured: true,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "启动多开",
            Steps:
            [
                "确认微信程序路径与当前安装位置一致",
                "设置需要同时运行的实例数量与启动间隔",
                "点击「启动多开」，等待新的微信窗口依次出现",
            ],
            Notes:
            [
                "多开前请先完全退出已登录的微信客户端",
                "部分安全软件可能拦截多开行为，请将本工具加入信任列表",
                "仅用于登录本人账号，请勿用于违规用途",
            ],
            Fields:
            [
                new("path", "微信程序路径", "path", Default: "{wechatPath}", Help: "自动检测到的微信主程序，可手动修改"),
                new("count", "实例数量", "number", Default: "2", Help: "同时运行的微信窗口数量", Min: 2, Max: 10),
                new("interval", "启动间隔", "select", Default: "0", Help: "微信 4.x 多开依赖快速连续启动，建议保持「立即连续启动」",
                    Options: ["0|立即连续启动（推荐）", "1|1 秒", "2|2 秒", "3|3 秒"]),
            ],
            DemoLogs:
            [
                "正在读取微信安装路径…",
                "已定位 Weixin.exe（版本 4.1.13.65）",
                "正在启动微信实例…",
                "已启动第 1 个实例（PID 21888）",
                "等待 2 秒后启动下一个实例…",
                "已启动第 2 个实例（PID 26340）",
                "多开完成，共启动 2 个实例",
            ],
            DemoResultTitle: "已启动 2 个微信实例",
            DemoResultLines: ["实例 1 · PID 21888 · 已启动", "实例 2 · PID 26340 · 已启动", "耗时 2.4 秒"]),

        new(
            Id: "account-switch",
            Name: "账号切换",
            Summary: "备份登录状态并重启微信到登录界面，方便切换多个账号",
            Description: "备份当前账号的本地登录配置，关闭微信并按需重启到登录界面；微信 4.x 不支持免扫码自动切换，重启后需在登录界面手动确认要登录的账号。",
            CategoryId: "account",
            Icon: "i-users",
            Tags: ["账号", "切换"],
            Hot: false,
            Featured: false,
            RequiresClose: true,
            Version: "v0.1",
            ActionLabel: "切换账号",
            Steps:
            [
                "选择要切换到的目标账号",
                "选择切换方式：重启微信或仅退出当前账号",
                "点击「切换账号」，按提示在微信中确认登录",
            ],
            Notes:
            [
                "切换账号前请确保已记住目标账号的登录密码",
                "微信 4.x 不支持自动登录其他账号，切换完成后需在微信登录界面确认登录",
                "切换过程中会短暂关闭微信客户端",
            ],
            Fields:
            [
                new("target", "目标账号", "select", Default: "auto", Help: "微信 4.x 不支持自动登录其他账号，切换后会重启到登录界面，请在微信中确认登录",
                    Options: ["auto|自动（重启到登录界面）", "other|切换到另一个已保存账号", "new|添加新账号…"]),
                new("mode", "切换方式", "radio", Default: "restart", Help: "重启方式更稳定，退出方式不会自动登录目标账号",
                    Options: ["restart|重启微信并切换", "logout|仅退出当前账号"]),
                new("backup", "切换前备份登录状态", "toggle", Default: "true", Help: "备份当前账号的本地登录配置，便于随时切回"),
            ],
            DemoLogs:
            [
                "正在读取已保存的账号配置…",
                "找到 2 个已保存账号",
                "正在备份当前账号登录状态…",
                "备份完成：login_state_backup.json",
                "正在关闭当前微信进程…",
                "正在重新启动微信到登录界面…",
                "微信已重启，请在登录界面选择要登录的账号",
            ],
            DemoResultTitle: "微信已重启，请在登录界面切换账号",
            DemoResultLines: ["切换方式 · 重启微信并切换", "登录状态备份 · 已保存", "耗时 3.1 秒"]),

        new(
            Id: "process-manager",
            Name: "进程管理",
            Summary: "查看微信进程状态，一键重启或结束客户端",
            Description: "实时查看本机微信进程数量与资源占用，支持一键重启、结束全部进程或仅结束多开实例。",
            CategoryId: "account",
            Icon: "i-activity",
            Tags: ["进程", "维护"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "执行操作",
            Steps:
            [
                "选择要执行的进程操作",
                "确认是否需要强制结束进程",
                "点击「执行操作」，等待结果返回",
            ],
            Notes:
            [
                "结束进程前请确认没有正在发送的文件或消息",
                "强制结束可能导致微信下次启动时进行数据修复",
                "重启操作会在结束进程后自动重新启动微信",
            ],
            Fields:
            [
                new("action", "操作类型", "radio", Default: "restart",
                    Options: ["restart|重启微信", "kill-all|结束全部进程", "kill-extra|仅结束多开实例"]),
                new("force", "强制结束进程", "toggle", Default: "false", Help: "强制结束可能导致未保存的聊天记录丢失"),
            ],
            DemoLogs:
            [
                "正在枚举微信进程…",
                "发现 3 个 Weixin.exe 进程（PID 21888 / 26340 / 27536）",
                "正在结束微信进程…",
                "进程已全部结束",
                "正在重新启动微信…",
                "微信已重新启动（PID 30124）",
            ],
            DemoResultTitle: "微信已重启",
            DemoResultLines: ["结束进程 · 3 个", "新进程 PID · 30124", "耗时 2.8 秒"]),

        new(
            Id: "env-check",
            Name: "环境检测",
            Summary: "检测微信安装路径、版本号与数据目录",
            Description: "一键检查本机微信的安装位置、版本信息、运行状态与数据目录，为其他工具提供准确的路径。",
            CategoryId: "account",
            Icon: "i-monitor-check",
            Tags: ["检测", "环境"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始检测",
            Steps:
            [
                "保持默认检测项即可完成全面检查",
                "点击「开始检测」",
                "查看检测结果，确认微信环境正常",
            ],
            Notes:
            [
                "检测过程只读取本机信息，不会修改任何文件",
                "若未检测到微信，请手动确认安装路径",
                "微信 4.x 与 3.x 的数据目录名称不同（xwechat_files / WeChat Files）",
            ],
            Fields:
            [
                new("dataDir", "同时检查数据目录", "toggle", Default: "true", Help: "读取微信数据目录位置与占用空间"),
                new("process", "检查运行中的进程", "toggle", Default: "true", Help: "列出当前运行中的微信进程与版本"),
            ],
            DemoLogs:
            [
                "正在检测微信安装路径…",
                "已找到 Weixin.exe（版本 4.1.13.65）",
                "正在检查运行中的进程…",
                "发现 3 个运行中的微信进程",
                "正在读取数据目录…",
                @"数据目录：Documents\xwechat_files",
                "环境检测完成",
            ],
            DemoResultTitle: "微信环境正常",
            DemoResultLines: ["版本 · 4.1.13.65（微信 4.x）", "进程 · 3 个运行中", "数据目录 · 已找到"]),

        // ───────────── 聊天记录 ─────────────
        new(
            Id: "chat-backup",
            Name: "聊天记录备份",
            Summary: "将微信数据目录完整备份到本地指定位置",
            Description: "把聊天记录、图片、视频与文件完整备份到本地磁盘，支持增量备份与压缩归档。",
            CategoryId: "chat",
            Icon: "i-archive",
            Tags: ["备份", "聊天记录"],
            Hot: true,
            Featured: false,
            RequiresClose: true,
            Version: "v0.2",
            ActionLabel: "开始备份",
            Steps:
            [
                "确认微信数据目录与备份位置",
                "选择完整备份或增量备份，以及是否压缩归档",
                "点击「开始备份」，等待进度完成",
            ],
            Notes:
            [
                "备份前建议先退出微信，避免文件被占用",
                "备份文件包含聊天记录等隐私数据，请妥善保管",
                "数据量较大时备份可能需要数分钟，可随时停止",
            ],
            Fields:
            [
                new("source", "微信数据目录", "path", Default: "{dataDir}", Help: "自动检测到的账号数据目录，可手动修改"),
                new("target", "备份位置", "path", Default: @"{desktop}\WeChatTools\backup", Help: "备份文件保存的文件夹"),
                new("mode", "备份方式", "radio", Default: "full", Help: "增量备份只复制上次备份后新增或修改的文件",
                    Options: ["full|完整备份", "incremental|增量备份"]),
                new("compress", "压缩备份", "toggle", Default: "true", Help: "将备份打包为 zip，节省磁盘空间"),
            ],
            DemoLogs:
            [
                "正在扫描数据目录…",
                "发现 12,486 个文件，共 3.2 GB",
                "正在复制聊天数据库…",
                "正在复制图片与视频文件…",
                "正在生成压缩包 backup_20261228.zip…",
                "备份完成，已写入 3.2 GB",
            ],
            DemoResultTitle: "备份完成",
            DemoResultLines: [@"备份位置 · Desktop\WeChatTools\backup", "文件数量 · 12,486 个", "备份大小 · 3.2 GB", "耗时 48.6 秒"]),

        new(
            Id: "chat-restore",
            Name: "备份还原",
            Summary: "把聊天记录备份还原到微信账号数据目录",
            Description: "把「聊天记录备份」生成的 zip 压缩包或 data 备份目录还原回微信账号的数据目录，换电脑或数据异常时快速恢复；还原前会自动保留目标目录的数据库。",
            CategoryId: "chat",
            Icon: "i-rotate-ccw",
            Tags: ["还原", "备份", "恢复"],
            Hot: false,
            Featured: false,
            RequiresClose: true,
            Version: "v0.1",
            ActionLabel: "开始还原",
            Steps:
            [
                "完全退出微信客户端",
                "选择备份文件（backup_*.zip）或备份目录",
                "确认还原目标账号目录与还原方式，点击「开始还原」",
                "完成后重新打开微信确认聊天记录",
            ],
            Notes:
            [
                "还原前请完全退出微信，否则数据库文件被占用无法覆盖",
                @"「覆盖同名文件」会先把目标目录的 db_storage 备份到 Desktop\WeChatTools\backup\pre_restore_*",
                @"「清空目标目录后还原」会把原目录改名保留在旁边（*.pre-restore-*），确认无误后可手动删除",
                "只能还原到同一微信账号的数据目录，跨账号还原无效",
            ],
            Fields:
            [
                new("backup", "备份文件或目录", "file", Default: "", Placeholder: "选择 backup_*.zip 或备份目录", Help: "支持「聊天记录备份」生成的压缩包（zip）或未压缩的备份目录（含 data 或 db_storage）"),
                new("target", "还原目标目录", "path", Default: "{dataDir}", Help: "微信账号数据目录，默认当前账号"),
                new("mode", "还原方式", "radio", Default: "overwrite", Help: "覆盖方式保留目标目录中备份之外的文件；清空方式会先把原目录改名保留",
                    Options: ["overwrite|覆盖同名文件（推荐）", "replace|清空目标目录后还原"]),
            ],
            DemoLogs:
            [
                "正在检查备份…",
                "已识别压缩备份：backup_20261228_181500.zip（12,486 个文件）",
                "正在检查微信运行状态…",
                "微信已退出",
                "正在备份目标数据库…",
                "正在还原文件…",
                "还原完成，共还原 12,486 个文件（3.2 GB）",
            ],
            DemoResultTitle: "备份还原完成",
            DemoResultLines: ["还原文件 · 12,486 个（3.2 GB）", "还原方式 · 覆盖同名文件", "还原前备份 · 已保存", "耗时 18.6 秒"]),

        new(
            Id: "chat-import",
            Name: "聊天记录导入",
            Summary: "导入导出的 JSON 或备份数据，离线搜索、分析与导出",
            Description: "把「聊天记录导出」生成的 JSON 文件或「聊天记录备份」生成的备份数据导入工具箱，无需登录微信即可在「聊天记录搜索」「聊天记录分析」「聊天记录导出」中离线使用。",
            CategoryId: "chat",
            Icon: "i-message",
            Tags: ["导入", "离线", "聊天记录"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始导入",
            Steps:
            [
                "选择导出的 JSON 文件（或所在目录），或者备份的 zip / data 目录",
                "导入备份数据时选择密钥文件 key.txt 或填写单个密钥；导入导出 JSON 可留空",
                "点击「开始导入」，完成后在搜索 / 分析 / 导出中把「数据来源」选为「离线导入数据」",
            ],
            Notes:
            [
                "导入的数据只保存在本机，不会上传任何内容",
                "备份数据是加密的，需要之前「密钥提取」保存的 key.txt；若同一账号微信正在运行也可自动提取密钥",
                "离线数据只包含文字、卡片、语音转写等消息内容，导出时图片 / 视频 / 表情没有原文件会保留文字占位",
                "重复导入同名数据会覆盖旧的离线数据",
            ],
            Fields:
            [
                new("source", "导入来源", "file", Default: "", Placeholder: "选择导出的 JSON 文件/目录，或备份的 zip / 数据目录", Help: "支持「聊天记录导出」生成的 JSON 文件或所在目录，以及「聊天记录备份」生成的 zip 或 data 目录"),
                new("keyFile", "密钥文件", "file", Default: "", Placeholder: "可选：选择 key.txt（仅备份数据需要）", Help: "备份数据需要：选择「密钥提取」保存到文件的 key.txt；导入导出 JSON 时可留空"),
                new("key", "数据库密钥", "text", Default: "", Placeholder: "可选：64 位十六进制密钥，多个用空格或换行分隔", Help: "备份数据使用；留空时读取密钥文件，若仍为空则尝试从运行中的微信进程提取"),
                new("name", "离线数据名称", "text", Default: "", Placeholder: "留空自动命名（如 20261229_190500）", Help: "在搜索 / 分析 / 导出中选择离线数据时使用，留空按导入时间命名"),
            ],
            DemoLogs:
            [
                "正在检查导入来源…",
                "识别为导出 JSON 文件：全部聊天记录.json",
                "正在读取 全部聊天记录.json …",
                "已解析 186 个会话、24,860 条消息",
                "正在保存离线数据…",
                "导入完成：186 个会话、24,860 条消息，离线数据名称：20261229_190500",
            ],
            DemoResultTitle: "已导入 186 个会话",
            DemoResultLines: ["来源类型 · 导出 JSON", "会话数量 · 186 个", "消息数量 · 24,860 条", "离线数据名称 · 20261229_190500", "耗时 1.8 秒"]),

        new(
            Id: "chat-export",
            Name: "聊天记录导出",
            Summary: "把聊天记录导出为 HTML、AI 阅读版 Markdown、TXT 或 JSON 文件",
            Description: "选择会话与时间范围，将聊天记录导出为可读的 HTML 页面、AI 阅读版 Markdown、纯文本或结构化 JSON：HTML 可播放视频并显示表情包与图片，AI 阅读版按月拆分并内嵌图片/表情/视频引用，方便多模态 AI 直接阅读；TXT 保留引用/卡片/语音转写，JSON 含完整字段。",
            CategoryId: "chat",
            Icon: "i-file-down",
            Tags: ["导出", "聊天记录"],
            Hot: true,
            Featured: true,
            RequiresClose: true,
            Version: "v0.4",
            ActionLabel: "开始导出",
            Steps:
            [
                "选择要导出的会话范围与时间范围",
                "选择导出格式",
                "点击「开始导出」，完成后在输出目录查看文件",
            ],
            Notes:
            [
                "导出前无需退出微信，工具会读取数据库副本",
                "导出的文件包含聊天隐私，请勿随意分享",
                "HTML 会导出本地缓存的自定义表情包，并把本地已下载的视频复制到 videos 目录内嵌播放（视频较多时占用空间较大，可关闭「导出视频」）",
                "HTML 会解密本地图片到 images 目录；图片密钥只在微信查看图片时短暂出现，首次导出会等待最多 3 分钟，按提示在微信里点开一张图片即可（微信重启后需重新获取）",
                "AI 阅读版（Markdown）按月份拆分为 会话名-YYYY-MM.md 并生成 index.md 目录，图片/表情/视频用相对路径引用同目录的 images、stickers、videos 文件夹，多模态 AI 可直接打开查看；可选开启 OCR 把图片与表情里的文字写入图片说明",
                "TXT 是纯文本记录，保留日期分隔、引用、卡片与语音转写，适合直接阅读与检索",
                "JSON 含引用、卡片、语音、表情、视频等完整字段，适合二次处理",
                "微信 4.x 的语音音频存放在数据库语音库中，导出只包含时长与微信转文字内容",
            ],
            Fields:
            [
                new("dataSource", "数据来源", "select", Default: "live", Help: "「离线导入数据」需要先在「聊天记录导入」中导入",
                    Options: ["live|当前微信账号（实时读取）", "offline|离线导入数据"]),
                new("offlineName", "离线数据名称", "text", Default: "", Placeholder: "留空使用最近一次导入", Help: "可在「聊天记录导入」的结果中查看名称", ShowWhen: "dataSource=offline"),
                new("scope", "导出范围", "select", Default: "all", Help: "选择要导出的会话范围",
                    Options: ["all|全部会话", "single|指定会话"]),
                new("conversation", "指定会话", "conversation", Default: "", Help: "「指定会话」时生效，可按名称或 wxid 搜索", ShowWhen: "scope=single"),
                new("format", "导出格式", "radio", Default: "html", Help: "HTML 保留聊天气泡排版并可播放视频；AI 阅读版 Markdown 按月拆分并内嵌图片/表情/视频引用，适合交给 AI 阅读；TXT 适合直接阅读；JSON 含完整字段适合二次处理",
                    Options: ["html|HTML", "md|AI 阅读版（Markdown）", "txt|TXT", "json|JSON"]),
                new("video", "导出视频", "toggle", Default: "true", Help: "把本地已下载的视频复制到输出目录并在 HTML 中播放（HEVC 会自动转为 H.264；AI 阅读版中会引用视频文件与封面图）", ShowWhen: "format=html,md"),
                new("ocr", "图片/表情文字识别（OCR）", "toggle", Default: "false", Help: "用 Windows 自带 OCR 识别图片、表情与视频封面里的文字并写入 Markdown 的图片说明，帮助纯文本 AI 理解画面（会增加导出耗时）", ShowWhen: "format=md"),
                new("range", "时间范围", "select", Default: "all", Help: "只导出该时间段内的消息",
                    Options: ["all|全部时间", "year|最近一年", "quarter|最近三个月"]),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\export", Help: "导出文件保存的文件夹"),
            ],
            DemoLogs:
            [
                "正在读取会话列表…",
                "共找到 86 个会话",
                "正在解析聊天数据库…",
                "已读取 128,430 条消息",
                "正在生成 HTML 文件…",
                "正在复制图片与附件…",
                "导出完成",
            ],
            DemoResultTitle: "已导出 86 个会话",
            DemoResultLines: ["导出格式 · HTML", "消息数量 · 128,430 条", @"输出目录 · Desktop\WeChatTools\export", "耗时 12.4 秒"]),

        new(
            Id: "chat-analysis",
            Name: "聊天记录分析",
            Summary: "生成聊天年度报告、活跃时段与高频词云",
            Description: "从本地聊天记录中统计消息量、活跃时段、高频词与常用表情，生成一份属于你的聊天报告。",
            CategoryId: "chat",
            Icon: "i-chart",
            Tags: ["分析", "报告"],
            Hot: true,
            Featured: false,
            RequiresClose: true,
            Version: "v0.2",
            ActionLabel: "生成报告",
            Steps:
            [
                "选择要分析的会话与统计范围",
                "选择报告内容",
                "点击「生成报告」，完成后在页面查看并打开完整报告",
            ],
            Notes:
            [
                "分析过程只读取本地数据，不会上传任何内容",
                "报告会同时保存到桌面 WeChatTools\\reports 目录",
                "词云统计会过滤常见停用词",
            ],
            Fields:
            [
                new("dataSource", "数据来源", "select", Default: "live", Help: "「离线导入数据」需要先在「聊天记录导入」中导入",
                    Options: ["live|当前微信账号（实时读取）", "offline|离线导入数据"]),
                new("offlineName", "离线数据名称", "text", Default: "", Placeholder: "留空使用最近一次导入", Help: "可在「聊天记录导入」的结果中查看名称", ShowWhen: "dataSource=offline"),
                new("target", "分析对象", "select", Default: "all",
                    Options: ["all|全部会话", "single|指定会话"]),
                new("conversation", "指定会话", "conversation", Default: "", Help: "「指定会话」时生效，可按名称或 wxid 搜索", ShowWhen: "target=single"),
                new("report", "报告内容", "select", Default: "full",
                    Options: ["full|综合报告", "hours|活跃时段", "words|高频词云", "stats|消息统计"]),
                new("range", "统计范围", "select", Default: "year",
                    Options: ["year|最近一年", "quarter|最近三个月", "all|全部时间"]),
            ],
            DemoLogs:
            [
                "正在加载聊天记录…",
                "已读取 128,430 条消息",
                "正在统计消息量与活跃时段…",
                "正在提取高频词…",
                "正在生成图表与词云…",
                "报告已生成：chat_report_2026.html",
            ],
            DemoResultTitle: "报告已生成",
            DemoResultLines: ["消息总数 · 128,430 条", "最活跃时段 · 21:00 – 22:00", "高频词 Top 1 · 「哈哈」", "报告文件 · chat_report_2026.html"]),

        new(
            Id: "anti-recall",
            Name: "撤回消息查看",
            Summary: "在本机保留被撤回的消息内容，随时回看",
            Description: "在后台监听消息事件，把被撤回的文字、图片与文件记录保存在本机，不再错过重要信息。",
            CategoryId: "chat",
            Icon: "i-eye",
            Tags: ["防撤回", "监听"],
            Hot: true,
            Featured: true,
            RequiresClose: false,
            Version: "v0.2",
            ActionLabel: "开始监听",
            Steps:
            [
                "选择监听方式与记录保存位置",
                "点击「开始监听」，保持本工具在后台运行",
                "撤回事件会实时显示在页面「撤回记录」区域（带图片/表情/视频预览），点击「停止监听」结束",
            ],
            Notes:
            [
                "请保持微信与本工具同时运行",
                "监听期间约每 0.4 秒增量检查一次新消息，快撤回也能从 WAL 日志回捞原文，只读取数据库副本",
                "图片、表情、视频、文件、语音类撤回会从本地缓存导出原文件；语音会从微信语音库导出并转为 WAV，可在撤回记录卡片直接播放",
                "撤回记录仅保存在本机，不会上传到任何服务器",
            ],
            Fields:
            [
                new("mode", "监听方式", "radio", Default: "background", Help: "后台监听会持续记录所有会话的撤回消息",
                    Options: ["background|后台监听", "session|仅当前会话"]),
                new("conversation", "指定会话", "conversation", Default: "", Help: "「仅当前会话」时生效，可按名称或 wxid 搜索", ShowWhen: "mode=session"),
                new("save", "保存撤回记录到本地", "toggle", Default: "true", Help: "关闭后仅在本次运行期间保留记录"),
                new("target", "记录保存位置", "path", Default: @"{desktop}\WeChatTools\recall", Help: "撤回记录与图片的保存文件夹"),
            ],
            DemoLogs:
            [
                "正在初始化消息监听…",
                "已连接到微信本地消息通道",
                "监听已启动，正在等待消息事件…",
                "检测到撤回事件：联系人「文件传输助手」",
                "已保存撤回消息内容与时间",
                "监听运行中（已记录 1 条撤回消息）",
            ],
            DemoResultTitle: "监听已启动",
            DemoResultLines: ["监听方式 · 后台监听", "已记录撤回消息 · 1 条", @"保存位置 · Desktop\WeChatTools\recall"]),

        new(
            Id: "chat-search",
            Name: "聊天记录搜索",
            Summary: "跨会话全文搜索本地聊天记录",
            Description: "输入关键词即可在所有会话中检索聊天记录，支持按会话类型与匹配方式筛选。",
            CategoryId: "chat",
            Icon: "i-message-search",
            Tags: ["搜索", "聊天记录"],
            Hot: false,
            Featured: false,
            RequiresClose: true,
            Version: "v0.2",
            ActionLabel: "开始搜索",
            Steps:
            [
                "输入要搜索的关键词",
                "选择搜索范围与匹配方式",
                "点击「开始搜索」，查看匹配结果",
            ],
            Notes:
            [
                "搜索前无需退出微信，工具会只读解密数据库副本",
                "搜索结果只在本机显示，不会保存搜索历史",
                "关键词越具体，搜索结果越准确",
            ],
            Fields:
            [
                new("dataSource", "数据来源", "select", Default: "live", Help: "「离线导入数据」需要先在「聊天记录导入」中导入",
                    Options: ["live|当前微信账号（实时读取）", "offline|离线导入数据"]),
                new("offlineName", "离线数据名称", "text", Default: "", Placeholder: "留空使用最近一次导入", Help: "可在「聊天记录导入」的结果中查看名称", ShowWhen: "dataSource=offline"),
                new("keyword", "关键词", "text", Default: "", Placeholder: "输入要搜索的关键词，例如：合同", Help: "支持中文、英文与数字"),
                new("scope", "搜索范围", "select", Default: "all",
                    Options: ["all|全部会话", "group|仅群聊", "private|仅私聊"]),
                new("conversation", "限定会话", "conversation", Default: "", Help: "可选：只搜索指定会话，留空则搜索全部"),
                new("match", "匹配方式", "radio", Default: "contains", Help: "精确匹配只返回与关键词完全一致的消息",
                    Options: ["contains|包含关键词", "exact|精确匹配"]),
            ],
            DemoLogs:
            [
                "正在打开聊天数据库…",
                "正在搜索关键词「合同」…",
                "已扫描 86 个会话",
                "找到 12 条匹配消息",
                "正在整理搜索结果…",
                "搜索完成",
            ],
            DemoResultTitle: "找到 12 条匹配消息",
            DemoResultLines: ["关键词 · 「合同」", "涉及会话 · 4 个", "搜索耗时 · 1.2 秒"]),

        // ───────────── 文件与媒体 ─────────────
        new(
            Id: "dat-image",
            Name: "图片解密",
            Summary: "把微信加密的 .dat 图片还原为 PNG / JPG",
            Description: "批量识别微信数据目录中的 .dat 加密图片，自动判断原始格式并还原为可直接查看的图片。",
            CategoryId: "media",
            Icon: "i-image",
            Tags: ["解密", "图片"],
            Hot: true,
            Featured: true,
            RequiresClose: false,
            Version: "v0.2",
            ActionLabel: "开始解密",
            Steps:
            [
                "选择包含 .dat 文件的图片目录",
                "选择输出格式与输出目录",
                "点击「开始解密」，按提示在微信里点开一张聊天图片以获取密钥",
            ],
            Notes:
            [
                "解密只读取 .dat 文件并生成新文件，不会修改原始数据",
                "微信 4.x 的图片 .dat 使用 AES-128-ECB 加密，密钥只在微信查看图片时短暂出现在内存里；工具会自动扫描微信内存，首次使用请在微信里点开任意一张聊天图片",
                "微信重启后密钥会失效，重新运行本工具即可",
                "转换为 JPG / PNG 需要系统安装 ffmpeg；未安装时会保持原格式导出",
                "部分 .dat 文件可能是视频或语音，请使用对应的工具处理",
            ],
            Fields:
            [
                new("source", "图片目录", "path", Default: @"{dataDir}\msg\attach", Help: @"包含 .dat 文件的目录，例如 msg\attach"),
                new("format", "输出格式", "radio", Default: "keep", Help: "保持原格式会根据文件头自动识别 JPG 或 PNG",
                    Options: ["keep|保持原格式", "jpg|JPG", "png|PNG"]),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\images", Help: "解密后的图片保存位置"),
                new("recursive", "包含子目录", "toggle", Default: "true", Help: "递归处理目录下的所有子文件夹"),
                new("wait", "等待密钥", "select", Default: "300", Help: "未找到图片密钥时最多等待多久，期间在微信里点开任意一张聊天图片即可",
                    Options: ["0|不等待", "60|1 分钟", "120|2 分钟", "300|5 分钟", "600|10 分钟"]),
            ],
            DemoLogs:
            [
                "正在扫描目录中的 .dat 文件…",
                "发现 1,284 个 .dat 文件",
                "正在识别文件格式…",
                "JPG 962 个 / PNG 318 个 / 未知 4 个",
                "正在解密图片…",
                "已解密 1,280 张图片，跳过 4 个未知文件",
                "解密完成",
            ],
            DemoResultTitle: "已解密 1,280 张图片",
            DemoResultLines: ["输出格式 · 保持原格式", "JPG · 962 张 / PNG · 318 张", @"输出目录 · Desktop\WeChatTools\images", "耗时 6.8 秒"]),

        new(
            Id: "silk-audio",
            Name: "语音转 MP3",
            Summary: "从微信语音库或 .silk 文件导出并转换为 MP3 / WAV",
            Description: "直接把微信 4.x 语音库（media_0.db）里的语音导出并转换为通用的 MP3 或 WAV 格式，也可以批量转换目录中的 .silk / .amr 等音频文件。",
            CategoryId: "media",
            Icon: "i-audio-wave",
            Tags: ["语音", "转码"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始转换",
            Steps:
            [
                "选择语音来源（微信 4.x 语音库或指定目录）与导出范围",
                "选择输出格式与输出目录",
                "点击「开始转换」，完成后在输出目录试听",
            ],
            Notes:
            [
                "转换过程不会修改原始语音文件",
                "微信 4.x 的语音音频保存在本地语音库（media_0.db）中，默认直接从语音库按时间倒序导出",
                "SILK 语音使用内置解码器直接转换，不需要 ffmpeg；MP3 使用 Windows 内置编码器，编码不可用时自动输出 WAV",
                "指定目录中的 .amr / .m4a 等非 SILK 格式仍需本机 ffmpeg（可通过 FFMPEG_PATH 指定）",
                "部分语音可能已被微信清理，无法转换",
            ],
            Fields:
            [
                new("origin", "语音来源", "radio", Default: "wechat", Help: "微信 4.x 的语音保存在本地语音库 media_0.db，可直接导出转换",
                    Options: ["wechat|微信 4.x 语音库", "dir|指定目录"]),
                new("limit", "导出范围", "radio", Default: "100", Help: "从语音库按时间倒序导出最近的语音", ShowWhen: "origin=wechat",
                    Options: ["100|最近 100 条", "500|最近 500 条", "all|全部语音"]),
                new("source", "语音目录", "path", Default: @"{dataDir}\msg\attach", Help: "包含 .silk 或 .amr 语音文件的目录", ShowWhen: "origin=dir"),
                new("format", "输出格式", "radio", Default: "mp3", Help: "MP3 体积更小，WAV 为无损格式",
                    Options: ["mp3|MP3", "wav|WAV"]),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\audio", Help: "转换后的音频保存位置"),
            ],
            DemoLogs:
            [
                "正在提取数据库密钥…",
                "正在读取语音库…",
                "语音库中找到 21,499 条语音",
                "已导出 100 个语音",
                "转换完成",
            ],
            DemoResultTitle: "已转换 100 个语音文件",
            DemoResultLines: ["语音来源 · 微信 4.x 语音库（media_0.db）", "输出格式 · MP3", @"输出目录 · Desktop\WeChatTools\audio", "耗时 9.3 秒"]),

        new(
            Id: "dat-video",
            Name: "视频解密",
            Summary: "还原加密的 .mp4.dat 视频文件",
            Description: "识别微信数据目录中的视频文件：微信 4.x 的 .mp4 会直接复制到输出目录，旧版 .mp4.dat 会解密还原为可直接播放的 MP4 视频。",
            CategoryId: "media",
            Icon: "i-video",
            Tags: ["解密", "视频"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始解密",
            Steps:
            [
                "选择包含视频文件的目录",
                "设置输出目录",
                "点击「开始解密」，完成后打开输出目录播放视频",
            ],
            Notes:
            [
                "默认只读取原始文件，不会修改微信数据",
                "请确保目标磁盘有足够的剩余空间",
                "关闭「保留原始文件」后会在解密成功后永久删除原始 .mp4.dat 文件（不进回收站），请先确认解密结果可以正常播放",
            ],
            Fields:
            [
                new("source", "视频目录", "path", Default: @"{dataDir}\msg\video", Help: "包含 .mp4.dat 文件的目录"),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\videos", Help: "解密后的视频保存位置"),
                new("keep", "保留原始文件", "toggle", Default: "true", Help: "关闭后将在解密成功后删除原始 .dat 文件"),
            ],
            DemoLogs:
            [
                "正在扫描视频文件…",
                "发现 48 个 .mp4.dat 文件",
                "正在校验文件头…",
                "正在解密视频…",
                "已解密 48 个视频文件",
                "解密完成",
            ],
            DemoResultTitle: "已解密 48 个视频",
            DemoResultLines: ["输出格式 · MP4", "总大小 · 1.8 GB", @"输出目录 · Desktop\WeChatTools\videos", "耗时 14.2 秒"]),

        new(
            Id: "emoji-extract",
            Name: "表情包提取",
            Summary: "提取收藏的表情包与聊天中的表情图片",
            Description: "把微信收藏的表情与聊天中收到的表情图片批量导出，方便备份与在其他平台使用。",
            CategoryId: "media",
            Icon: "i-smile",
            Tags: ["表情", "提取"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始提取",
            Steps:
            [
                "选择要提取的表情来源",
                "设置输出目录",
                "点击「开始提取」，完成后在输出目录查看表情",
            ],
            Notes:
            [
                "提取的表情仅用于个人备份与使用",
                "将动态表情转换为 GIF 需要系统安装 ffmpeg；未安装时会按原始格式导出",
                "部分表情为微信专有格式，转换后可能出现帧率变化",
                "请尊重表情作者的版权",
            ],
            Fields:
            [
                new("source", "提取来源", "radio", Default: "all", Help: "收藏表情来自表情管理，聊天表情来自聊天记录",
                    Options: ["all|全部表情", "fav|收藏表情", "chat|聊天表情"]),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\emoji", Help: "表情图片保存位置"),
                new("gif", "导出为 GIF 动图", "toggle", Default: "true", Help: "将动态表情转换为通用 GIF 格式"),
            ],
            DemoLogs:
            [
                "正在读取表情索引…",
                "发现 186 个收藏表情 / 94 个聊天表情",
                "正在导出静态表情…",
                "正在转换动态表情为 GIF…",
                "已导出 280 个表情",
                "提取完成",
            ],
            DemoResultTitle: "已导出 280 个表情",
            DemoResultLines: ["收藏表情 · 186 个", "聊天表情 · 94 个", @"输出目录 · Desktop\WeChatTools\emoji", "耗时 5.1 秒"]),

        new(
            Id: "file-organizer",
            Name: "文件整理",
            Summary: "按文件类型与时间整理微信接收的文件",
            Description: "把微信接收的文件按类型、月份或「月份 + 类型」自动归类到不同文件夹，告别杂乱的下载目录。",
            CategoryId: "media",
            Icon: "i-folder",
            Tags: ["整理", "文件"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始整理",
            Steps:
            [
                "选择需要整理的文件目录",
                "选择整理方式",
                "点击「开始整理」，确认预览方案后执行",
            ],
            Notes:
            [
                "整理操作会移动文件，请先关闭正在使用这些文件的程序",
                "建议开启「先预览再执行」，确认无误后再移动",
                "按月份 + 类型会在源目录下生成「yyyy-MM/类型」两级文件夹；移动后聊天里的旧文件路径可能失效",
            ],
            Fields:
            [
                new("source", "文件目录", "path", Default: @"{dataDir}\msg\file", Help: "微信接收文件的存放目录"),
                new("mode", "整理方式", "radio", Default: "type", Help: "选择目标文件夹的归类规则",
                    Options: ["type|按文件类型", "month|按月份", "monthtype|按月份 + 类型"]),
                new("preview", "先预览再执行", "toggle", Default: "true", Help: "预览整理方案，确认后再移动文件"),
            ],
            DemoLogs:
            [
                "正在扫描文件目录…",
                "发现 1,024 个文件",
                "正在生成整理方案…",
                "文档 412 个 / 图片 386 个 / 压缩包 126 个 / 其他 100 个",
                "正在移动文件…",
                "整理完成，共移动 1,024 个文件",
            ],
            DemoResultTitle: "已整理 1,024 个文件",
            DemoResultLines: ["整理方式 · 按文件类型", "生成文件夹 · 4 个", "耗时 3.6 秒"]),

        // ───────────── 清理与维护 ─────────────
        new(
            Id: "cache-clean",
            Name: "缓存清理",
            Summary: "清理微信缓存、日志与更新安装包",
            Description: "扫描微信产生的缓存文件、日志与更新安装包，安全释放磁盘空间，不影响聊天记录。",
            CategoryId: "clean",
            Icon: "i-broom",
            Tags: ["清理", "空间"],
            Hot: true,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始清理",
            Steps:
            [
                "选择清理范围",
                "点击「开始清理」，等待扫描结果",
                "确认清理列表后执行清理",
            ],
            Notes:
            [
                "清理操作不会删除聊天记录与聊天文件",
                "清理前建议先退出微信，避免文件被占用",
                "清理后首次打开微信可能稍慢，属于正常现象",
            ],
            Fields:
            [
                new("scope", "清理范围", "select", Default: "all", Help: "选择要清理的文件类型",
                    Options: ["all|缓存与日志", "cache|仅缓存", "logs|仅日志", "updates|更新安装包"]),
                new("scan", "清理前先扫描", "toggle", Default: "true", Help: "扫描并列出将要清理的文件与可释放空间"),
            ],
            DemoLogs:
            [
                "正在扫描缓存文件…",
                "缓存 1.2 GB / 日志 86 MB / 更新包 412 MB",
                "正在清理缓存文件…",
                "正在清理日志文件…",
                "正在清理更新安装包…",
                "清理完成，共释放 1.7 GB 空间",
            ],
            DemoResultTitle: "已释放 1.7 GB 空间",
            DemoResultLines: ["缓存 · 1.2 GB", "日志 · 86 MB", "更新安装包 · 412 MB", "耗时 4.2 秒"]),

        new(
            Id: "big-file",
            Name: "大文件查找",
            Summary: "找出占用空间最大的聊天文件与视频",
            Description: "快速扫描微信数据目录，按大小列出最占空间的聊天文件、视频与图片，清理更有针对性。",
            CategoryId: "clean",
            Icon: "i-hard-drive",
            Tags: ["空间", "扫描"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始扫描",
            Steps:
            [
                "确认要扫描的数据目录",
                "设置大小阈值与显示数量",
                "点击「开始扫描」，查看占用空间最大的文件",
            ],
            Notes:
            [
                "扫描过程只读取文件信息，不会修改或删除文件",
                "数据目录较大时扫描可能需要一些时间",
                "删除文件前请确认不再需要该聊天内容",
            ],
            Fields:
            [
                new("source", "扫描目录", "path", Default: "{dataDir}", Help: "要扫描的微信数据目录"),
                new("threshold", "大小阈值", "select", Default: "50", Help: "只列出大于该大小的文件",
                    Options: ["10|10 MB", "50|50 MB", "100|100 MB", "500|500 MB"]),
                new("limit", "显示数量", "select", Default: "20", Help: "按文件大小排序后显示的数量",
                    Options: ["20|前 20 个", "50|前 50 个", "100|前 100 个"]),
            ],
            DemoLogs:
            [
                "正在扫描数据目录…",
                "已扫描 12,486 个文件",
                "正在按大小排序…",
                "发现 36 个大于 50 MB 的文件",
                "扫描完成",
            ],
            DemoResultTitle: "发现 36 个大文件",
            DemoResultLines: ["最大文件 · 视频 286 MB", "合计占用 · 4.6 GB", "扫描耗时 · 2.1 秒"]),

        new(
            Id: "dup-file",
            Name: "重复文件清理",
            Summary: "查找并清理重复的图片、视频与文件",
            Description: "通过内容哈希比对，找出微信数据目录中重复保存的图片、视频与文件，释放被浪费的空间。",
            CategoryId: "clean",
            Icon: "i-files",
            Tags: ["去重", "空间"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始查重",
            Steps:
            [
                "选择要查重的目录",
                "选择比对方式与处理方式（建议先选「仅列出结果」）",
                "点击「开始查重」，查看重复文件列表，确认后再移入回收站",
            ],
            Notes:
            [
                "建议先选择「仅列出结果」，确认无误后再处理",
                "移入回收站的文件可以从系统回收站恢复",
                "每组保留一份：优先保留不在 cache / temp 目录且创建时间最早的文件",
                "「文件名 + 大小」模式速度快，但移入回收站前会自动校验内容哈希，避免误删同名但内容不同的文件",
                "扫描微信数据目录时请谨慎：被微信引用的文件移走后可能导致聊天里的图片、视频无法显示",
            ],
            Fields:
            [
                new("source", "扫描目录", "path", Default: "{dataDir}", Help: "要查重的微信数据目录"),
                new("method", "比对方式", "radio", Default: "hash", Help: "内容哈希更准确，文件名比对速度更快",
                    Options: ["hash|内容哈希", "name|文件名 + 大小"]),
                new("action", "处理方式", "radio", Default: "list", Help: "移入回收站后可在系统回收站中恢复",
                    Options: ["list|仅列出结果", "recycle|移入回收站"]),
            ],
            DemoLogs:
            [
                "正在扫描目录…",
                "已扫描 12,486 个文件",
                "正在计算文件哈希…",
                "发现 214 组重复文件",
                "可释放空间约 1.3 GB",
                "查重完成",
            ],
            DemoResultTitle: "发现 214 组重复文件",
            DemoResultLines: ["可释放空间 · 1.3 GB", "比对方式 · 内容哈希", "处理方式 · 仅列出结果", "耗时 8.4 秒"]),

        new(
            Id: "data-migrate",
            Name: "数据迁移",
            Summary: "把微信数据目录迁移到其他磁盘并建立链接",
            Description: "当系统盘空间不足时，把微信数据目录安全迁移到其他磁盘，并在原位置建立目录链接，微信无需重新配置。",
            CategoryId: "clean",
            Icon: "i-move",
            Tags: ["迁移", "空间"],
            Hot: false,
            Featured: false,
            RequiresClose: true,
            Version: "v0.1",
            ActionLabel: "开始迁移",
            Steps:
            [
                "退出微信客户端",
                "确认原数据目录与目标目录",
                "点击「开始迁移」，等待文件复制与链接创建完成",
            ],
            Notes:
            [
                "迁移前请务必退出微信，并关闭占用数据目录的程序",
                "迁移过程会复制全部数据，请确保目标磁盘空间充足",
                "关闭「迁移后保留原目录」时，原目录会被替换为指向新位置的目录链接（原目录副本在确认前会临时保留，删除失败会提示保留路径）",
                "迁移完成后请重新打开微信，确认聊天记录正常显示",
            ],
            Fields:
            [
                new("source", "原数据目录", "path", Default: "{dataDir}", Help: "当前微信数据目录位置"),
                new("target", "目标目录", "path", Default: @"D:\WeChatData", Help: "迁移后的新数据目录，建议选择空间充足的磁盘"),
                new("keep", "迁移后保留原目录", "toggle", Default: "false", Help: "关闭后原目录将替换为指向新位置的目录链接"),
            ],
            DemoLogs:
            [
                "正在检查目标磁盘空间…",
                "目标磁盘可用空间 186 GB",
                "正在复制数据文件…",
                "已复制 12,486 个文件（3.2 GB）",
                "正在创建目录链接…",
                "数据迁移完成",
            ],
            DemoResultTitle: "数据迁移完成",
            DemoResultLines: [@"新数据目录 · D:\WeChatData", "已复制 · 3.2 GB", "目录链接 · 已创建", "耗时 62.5 秒"]),

        // ───────────── 数据库与安全 ─────────────
        new(
            Id: "db-decrypt",
            Name: "数据库解密",
            Summary: "解密微信本地 SQLCipher 数据库为可读文件",
            Description: "使用数据库密钥解密微信本地加密数据库，生成可用 SQLite 工具直接打开的标准数据库文件。",
            CategoryId: "data",
            Icon: "i-database",
            Tags: ["数据库", "解密"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "开始解密",
            Steps:
            [
                "确认数据库目录位置",
                "填写密钥，或留空自动从微信进程获取",
                "点击「开始解密」，完成后使用 SQLite 工具打开",
            ],
            Notes:
            [
                "解密后的数据库包含完整聊天记录，请妥善保管",
                "自动获取密钥需要微信保持登录运行；手动填写密钥时建议先退出微信，避免写入冲突",
                "仅用于管理本人账号的本地数据",
            ],
            Fields:
            [
                new("source", "数据库目录", "path", Default: @"{dataDir}\db_storage", Help: "微信 4.x 的数据库目录通常为 db_storage"),
                new("key", "数据库密钥", "text", Default: "", Placeholder: "留空则自动从微信进程获取", Help: "64 位十六进制密钥，留空时自动提取"),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\db", Help: "解密后的数据库保存位置"),
            ],
            DemoLogs:
            [
                "正在扫描数据库文件…",
                "发现 12 个加密数据库",
                "正在从微信进程获取密钥…",
                "密钥获取成功（已脱敏显示）",
                "正在解密 message_0.db …",
                "正在解密 contact.db …",
                "已解密 12 个数据库",
            ],
            DemoResultTitle: "已解密 12 个数据库",
            DemoResultLines: ["输出格式 · SQLite 3", @"输出目录 · Desktop\WeChatTools\db", "耗时 3.4 秒"]),

        new(
            Id: "key-extract",
            Name: "密钥提取",
            Summary: "从微信进程内存中提取数据库解密密钥",
            Description: "读取运行中的微信进程内存，定位并提取本地数据库的加密密钥，供数据库解密等工具使用。",
            CategoryId: "data",
            Icon: "i-key",
            Tags: ["密钥", "数据库"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "提取密钥",
            Steps:
            [
                "保持微信处于登录并运行状态",
                "选择微信版本或使用自动识别",
                "点击「提取密钥」，复制或保存提取结果",
            ],
            Notes:
            [
                "密钥仅保存在本机，本工具不会上传任何数据",
                "微信重启后密钥可能发生变化，需要重新提取",
                "请勿将密钥分享给他人，它可以直接解密你的聊天数据库",
            ],
            Fields:
            [
                new("version", "微信版本", "select", Default: "auto", Help: "自动识别会读取当前运行进程的版本号",
                    Options: ["auto|自动识别", "4|微信 4.x", "3|微信 3.9.x"]),
                new("output", "输出方式", "radio", Default: "screen", Help: "保存到文件时会写入输出目录的 key.txt",
                    Options: ["screen|显示在界面", "file|保存到文件"]),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\key", Help: "保存到文件时写入该目录的 key.txt", ShowWhen: "output=file"),
            ],
            DemoLogs:
            [
                "正在查找微信进程…",
                "已定位 Weixin.exe（PID 27536）",
                "正在读取进程内存…",
                "正在匹配密钥特征…",
                "密钥提取成功（已脱敏显示）",
                "提取完成",
            ],
            DemoResultTitle: "密钥提取成功",
            DemoResultLines: ["进程 · Weixin.exe（PID 27536）", "密钥 · 64 位十六进制（已脱敏）", "耗时 1.6 秒"]),

        // ───────────── 实用工具 ─────────────
        new(
            Id: "qr-tool",
            Name: "二维码工具",
            Summary: "解析与生成微信二维码、群二维码",
            Description: "解析微信个人码、群码与小程序码的内容，或把文本与链接生成可扫描的二维码图片。",
            CategoryId: "utility",
            Icon: "i-qr",
            Tags: ["二维码", "小工具"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "执行",
            Steps:
            [
                "选择解析或生成二维码",
                "填写内容或选择二维码图片",
                "点击「执行」，查看解析结果或生成的二维码",
            ],
            Notes:
            [
                "解析过程只在本机进行，不会上传图片",
                "请勿用于生成或传播违规内容",
                "生成的二维码默认保存在输出目录",
            ],
            Fields:
            [
                new("mode", "操作类型", "radio", Default: "decode", Help: "解析支持图片文件，生成支持文本与链接",
                    Options: ["decode|解析二维码", "encode|生成二维码"]),
                new("content", "二维码内容或图片路径", "text", Default: "", Placeholder: "输入文本 / 链接，或选择二维码图片", Help: "解析模式下填写图片路径，生成模式下填写要编码的内容"),
                new("target", "输出目录", "path", Default: @"{desktop}\WeChatTools\qr", Help: "生成的二维码图片保存位置", ShowWhen: "mode=encode"),
            ],
            DemoLogs:
            [
                "正在读取二维码图片…",
                "正在识别二维码内容…",
                "解析成功：wxp://f2f0…（微信个人码）",
                "执行完成",
            ],
            DemoResultTitle: "解析成功",
            DemoResultLines: ["二维码类型 · 微信个人码", "内容长度 · 42 个字符", "耗时 0.4 秒"]),

        new(
            Id: "link-convert",
            Name: "链接转换",
            Summary: "转换 weixin:// 链接、小程序码与普通链接",
            Description: "把微信内部链接、小程序路径与普通 URL 相互转换，方便在电脑上打开或分享。",
            CategoryId: "utility",
            Icon: "i-link",
            Tags: ["链接", "小工具"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "转换链接",
            Steps:
            [
                "粘贴需要转换的链接",
                "选择目标格式",
                "点击「转换链接」，复制转换结果",
            ],
            Notes:
            [
                "部分链接带有有效期，过期后需要重新获取",
                "转换过程只在本机完成，不会访问外部网络",
                "请勿用于绕过平台安全限制",
            ],
            Fields:
            [
                new("source", "原始链接", "text", Default: "", Placeholder: "粘贴 weixin:// 链接、小程序路径或普通 URL", Help: "支持 weixin://、wxaurl.cn 短链与小程序路径"),
                new("target", "目标格式", "select", Default: "url", Help: "选择要转换成的目标格式",
                    Options: ["url|普通 URL", "miniapp|小程序路径", "qr|二维码内容"]),
            ],
            DemoLogs:
            [
                "正在解析链接…",
                "识别为微信内部链接（weixin://）",
                "正在转换为普通 URL…",
                "转换完成",
            ],
            DemoResultTitle: "转换完成",
            DemoResultLines: ["原始类型 · weixin:// 链接", "目标格式 · 普通 URL", "耗时 0.2 秒"]),

        new(
            Id: "timestamp",
            Name: "时间戳转换",
            Summary: "微信消息时间戳与日期时间互转",
            Description: "在 Unix 时间戳与本地日期时间之间快速互转，支持秒与毫秒两种精度。",
            CategoryId: "utility",
            Icon: "i-clock",
            Tags: ["时间", "小工具"],
            Hot: false,
            Featured: false,
            RequiresClose: false,
            Version: "v0.1",
            ActionLabel: "转换",
            Steps:
            [
                "输入时间戳或日期时间",
                "选择时间戳精度",
                "点击「转换」，查看转换结果",
            ],
            Notes:
            [
                "日期时间按本机时区（Asia/Shanghai）解析",
                "毫秒时间戳为 13 位数字",
                "转换结果仅供参考，请以实际显示为准",
            ],
            Fields:
            [
                new("value", "时间戳或日期时间", "text", Default: "", Placeholder: "例如 1798449600 或 2026-12-28 17:20:00", Help: "自动识别输入的是时间戳还是日期时间"),
                new("unit", "时间戳精度", "radio", Default: "s", Help: "微信消息时间戳通常为秒级",
                    Options: ["s|秒（10 位）", "ms|毫秒（13 位）"]),
            ],
            DemoLogs:
            [
                "正在识别输入格式…",
                "识别为 Unix 时间戳（秒）",
                "正在转换…",
                "转换完成",
            ],
            DemoResultTitle: "转换完成",
            DemoResultLines: ["时间戳 · 1798449600", "本地时间 · 2026-12-28 17:20:00", "耗时 0.1 秒"]),
    ];

    public static ToolCategory? GetCategory(string? id) =>
        Categories.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ToolDefinition? GetTool(string? id) =>
        Tools.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<ToolDefinition> GetToolsByCategory(string categoryId) =>
        Tools.Where(t => t.CategoryId == categoryId).ToList();

    public static IReadOnlyList<ClientTool> GetClientTools()
    {
        var categories = Categories.ToDictionary(c => c.Id);
        return Tools.Select(t =>
        {
            var c = categories[t.CategoryId];
            return new ClientTool(t.Id, t.Name, t.Summary, c.Id, c.Name, c.Accent, t.Icon, t.Hot, t.Tags);
        }).ToList();
    }

    public static (string Value, string Label) ParseOption(string raw)
    {
        var idx = raw.IndexOf('|');
        return idx < 0 ? (raw, raw) : (raw[..idx], raw[(idx + 1)..]);
    }

    public static string ResolveTokens(string? value, WeChatStatus status)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var dataDir = status.DataPath ?? Path.Combine(docs, "xwechat_files");
        var wechatPath = status.InstallPath ?? @"C:\Program Files\Tencent\Weixin\Weixin.exe";
        return value
            .Replace("{dataDir}", dataDir)
            .Replace("{desktop}", desktop)
            .Replace("{wechatPath}", wechatPath);
    }
}
