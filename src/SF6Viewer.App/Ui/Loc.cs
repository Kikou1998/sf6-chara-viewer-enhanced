using System.Globalization;

namespace SF6Viewer.App.Ui;

/// <summary>
/// UI language. Texts are written in English in the code and looked up here; a missing entry shows the English text.
/// All Chinese texts are also baked into the font atlas (see <see cref="Theme"/>), so every entry must live in this table.
/// </summary>
public static class Loc
{
    /// <summary>Current language is Traditional Chinese</summary>
    public static bool Zh { get; private set; }

    /// <summary>"auto" (system language), "zh" or "en"</summary>
    public static void Set(string? language) =>
        Zh = language switch
        {
            "zh" => true,
            "en" => false,
            _ => CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase),
        };

    public static string T(string en) => Zh && Table.TryGetValue(en, out var zh) ? zh : en;
    public static string F(string en, params object[] args) => string.Format(T(en), args);

    /// <summary>Fighter name in the current language</summary>
    public static string Fighter(int id)
    {
        if (!Fighters.TryGetValue(id, out var n)) return $"esf{id:000}";
        return Zh ? n.zh : n.en;
    }
    public static string FighterEnglish(int id) => Fighters.TryGetValue(id, out var n) ? n.en : $"esf{id:000}";

    // esf number → fighter, checked against renders of each costume 001
    private static readonly Dictionary<int, (string en, string zh)> Fighters = new()
    {
        [1] = ("Ryu", "隆"), [2] = ("Luke", "盧克"), [3] = ("Kimberly", "金柏莉"), [4] = ("Chun-Li", "春麗"),
        [5] = ("Manon", "曼儂"), [6] = ("Zangief", "桑吉爾夫"), [7] = ("JP", "JP"), [8] = ("Dhalsim", "達爾錫"),
        [9] = ("Cammy", "嘉米"), [10] = ("Ken", "肯"), [11] = ("Dee Jay", "迪傑"), [12] = ("Lily", "莉莉"),
        [13] = ("A.K.I.", "A.K.I."), [14] = ("Rashid", "拉希德"), [15] = ("Blanka", "布蘭卡"), [16] = ("Juri", "蛛俐"),
        [17] = ("Marisa", "瑪麗莎"), [18] = ("Guile", "古烈"), [19] = ("Ed", "艾德"), [20] = ("E. Honda", "本田"),
        [21] = ("Jamie", "杰米"), [22] = ("Akuma", "豪鬼"), [25] = ("Sagat", "沙加特"), [26] = ("M. Bison", "維加"),
        [27] = ("Terry", "泰瑞"), [28] = ("Mai", "不知火舞"), [29] = ("Elena", "伊蓮娜"), [30] = ("C. Viper", "C.薇琵"),
        [31] = ("Alex", "亞歷克斯"), [32] = ("Ingrid", "英格麗"), [33] = ("Yasmine", "Yasmine"), [34] = ("Arjun", "Arjun"),
    };

    private static readonly Dictionary<string, string> Table = new()
    {
        // Header and main actions
        ["SF6 Mod & Costume Viewer"] = "SF6 模組與服裝檢視器",
        ["Reload"] = "重新載入",
        ["Loading..."] = "載入中…",
        ["Desktop pet"] = "桌寵模式",
        ["Put {0} on your desktop"] = "把{0}放到桌面上",
        ["Put this character on the desktop (transparent, always on top).\nDrag to move, click to attack, double-click to taunt,\nwheel to resize, right-click for the menu."] =
            "把目前的角色放到桌面上（透明背景、永遠在最上層）。\n拖曳移動、點一下攻擊、點兩下挑釁，\n滾輪調大小、右鍵打開選單。",
        ["Re-read changed files (F5). Use it after installing or changing a mod."] = "重新讀取有變動的檔案（F5）。裝好或改了模組之後按一下。",
        ["Language"] = "語言",
        ["Auto"] = "跟隨系統",
        ["Left drag: orbit    Right drag: pan    Wheel: zoom    F5: reload"] = "左鍵拖曳：旋轉　右鍵拖曳：平移　滾輪：縮放　F5：重新載入",

        // Tabs
        ["Character"] = "角色",
        ["Motion"] = "動作",
        ["Look"] = "畫面",
        ["Tools"] = "工具",

        // Character tab
        ["Search"] = "搜尋",
        ["Search fighters..."] = "搜尋角色…",
        ["Costume"] = "服裝",
        ["Color"] = "顏色",
        ["Off"] = "關",
        ["No color (gray)"] = "不上色（灰）",
        ["This costume has no color presets"] = "這套服裝沒有配色檔",
        ["Open the game folder first (Tools tab)"] = "請先在「工具」分頁選擇遊戲資料夾",
        ["{0} costumes"] = "{0} 套服裝",
        ["Parts"] = "部件",
        ["Part"] = "部件",
        ["Source"] = "來源",
        ["Triangles"] = "三角面",
        ["Mod"] = "模組",
        ["Mod file (loose)"] = "模組檔（散裝）",
        ["Mesh groups ({0})"] = "網格群組（{0}）",
        ["group {0}"] = "群組 {0}",
        ["Warnings ({0})"] = "警告（{0}）",

        // Motion tab
        ["Load a character first"] = "請先載入角色",
        ["Play animation"] = "播放動作",
        ["In place"] = "原地",
        ["Facial expressions"] = "臉部表情",
        ["Play the game's facial animation (eyes, mouth, brows) with the motion"] = "動作播放時，同時播放遊戲的臉部表情動畫（眼睛、嘴巴、眉毛）",
        ["Face: {0}"] = "表情：{0}",
        ["Keep the character on the spot (ignore walking / dashing movement)"] = "讓角色留在原地（忽略走路、衝刺的位移）",
        ["Motion list"] = "動作清單",
        ["Clip"] = "動作片段",
        ["(choose)"] = "（請選擇）",
        ["Loading motion list..."] = "動作清單載入中…",
        ["Play"] = "播放",
        ["Pause"] = "暫停",
        ["Loop"] = "循環",
        ["Speed"] = "速度",
        ["frame %.0f / {0}"] = "第 %.0f / {0} 格",
        ["{0} tracks, {1} match this model"] = "{0} 條骨骼動作，{1} 條對得上這個模型",
        ["{0} clips"] = "{0} 個動作",
        ["Physics"] = "物理",
        ["Hair / cloth / jiggle physics"] = "頭髮／衣服／晃動物理",
        ["Reset"] = "重設",
        ["Swing amount"] = "擺動幅度",
        ["Scales how far hair, cloth and jiggle may move (1 = game settings)"] = "頭髮、衣服、晃動能擺多遠（1 = 遊戲設定）",
        ["Gravity"] = "重力",
        ["{0} swinging bones"] = "{0} 根擺動骨骼",
        [" (game physics data)"] = "（遊戲物理資料）",
        [" (guessed from bone names)"] = "（依骨骼名稱推測）",

        // Look tab
        ["Lighting"] = "光線",
        ["Light direction"] = "光線方向",
        ["Light height"] = "光線高度",
        ["Ambient light"] = "環境光",
        ["Exposure"] = "曝光",
        ["Materials"] = "材質",
        ["Specular"] = "反光",
        ["Strength of highlights and reflections"] = "高光與反射的強度",
        ["Roughness"] = "粗糙度",
        ["Below 1 = glossier / oilier skin and cloth (scales the material roughness)"] = "小於 1 = 皮膚和布料更亮、更油",
        ["Skin bumps"] = "皮膚凹凸",
        ["Strength of the skin normal map (muscles, veins, knees). Lower = smoother skin; 1 = full map"] = "皮膚法線貼圖強度（肌肉、血管、膝蓋）。越低越光滑；1 = 完整",
        ["Normal maps"] = "法線貼圖",
        ["Effects"] = "特效",
        ["Shadows"] = "陰影",
        ["Shadows from the key light (hair on the face, arms on the body)"] = "主光源的陰影（頭髮落在臉上、手臂落在身上）",
        ["Post effects"] = "後製特效",
        ["HDR rendering with ambient occlusion, bloom, filmic tone mapping and vignette"] = "HDR 算圖，含環境光遮蔽、光暈、電影色調和暗角",
        ["Ambient occlusion"] = "環境光遮蔽",
        ["AO strength"] = "遮蔽強度",
        ["Bloom"] = "光暈",
        ["Vignette"] = "暗角",
        ["Tone mapping"] = "色調",
        ["Filmic (ACES)"] = "電影感（ACES）",
        ["Soft"] = "柔和",
        ["Debug view"] = "除錯檢視",
        ["View"] = "檢視",
        ["Lit"] = "正常",
        ["Albedo only"] = "只看底色",
        ["Normals"] = "法線",
        ["Wireframe"] = "線框",
        ["Max texture size"] = "貼圖最大尺寸",
        ["8192 (full)"] = "8192（原尺寸）",
        ["Frame model"] = "鏡頭對準角色",
        ["{0} textures on GPU"] = "顯示卡上有 {0} 張貼圖",

        // Tools tab
        ["Game folder"] = "遊戲資料夾",
        ["Browse..."] = "瀏覽…",
        ["Choosing..."] = "選擇中…",
        ["Auto-detect"] = "自動尋找",
        ["Open"] = "開啟",
        ["Paks ({0})"] = "封包（{0}）",
        ["Open single .mesh"] = "開啟單一 .mesh 檔",
        ["Paste + Load"] = "貼上並載入",
        ["Load"] = "載入",
        ["Texture test"] = "貼圖檢查",
        ["Source: loose file (mod)"] = "來源：散裝檔（模組）",
        ["Source: {0}"] = "來源：{0}",

        // Status
        ["Choose the game folder"] = "請選擇遊戲資料夾",
        ["No SF6 game files (re_chunk_000.pak) in this folder:\n{0}"] = "這個資料夾裡沒有 SF6 的遊戲檔（re_chunk_000.pak）：\n{0}",
        ["Still loading. Try again in a moment"] = "還在載入，請稍等再試",
        ["Loaded {0} paks, found {1} characters"] = "已讀取 {0} 個封包，找到 {1} 個角色",
        ["Failed to open: {0}"] = "開啟失敗：{0}",
        ["File not found: {0}"] = "找不到檔案：{0}",
        ["No model files for this costume"] = "這套服裝沒有模型檔",
        ["Loaded {0} parts, {1} triangles ({2}s)"] = "已載入 {0} 個部件、{1} 個三角面（{2} 秒）",
        [", {0} warnings"] = "，{0} 個警告",
        ["Load failed: {0}"] = "載入失敗：{0}",
        ["Reloading..."] = "重新載入中…",
        ["SF6 not found in any Steam library. Use Browse... to pick the folder"] = "在 Steam 資料庫裡找不到 SF6，請用「瀏覽…」選擇資料夾",
        ["Folder picker failed: {0}"] = "選擇資料夾失敗：{0}",
        ["Desktop pet started"] = "桌寵已啟動",
        ["Could not start the desktop pet: {0}"] = "無法啟動桌寵：{0}",
        ["Clipboard is empty"] = "剪貼簿是空的",
        ["Texture: {0}"] = "貼圖：{0}",
    };

    /// <summary>Every Chinese character the UI can show (for the font atlas)</summary>
    public static string AllChineseText => string.Concat(Table.Values) + string.Concat(Fighters.Values.Select(f => f.zh)) + "中文繁體";
}
