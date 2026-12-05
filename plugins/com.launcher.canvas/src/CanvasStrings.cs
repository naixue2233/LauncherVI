namespace LauncherV.Canvas;

/// <summary>
/// The canvas' own UI text, kept inside the plugin.
///
/// The launcher's string table only carries the plugin-management page; everything the
/// canvas itself displays lives here, so the host does not grow a vocabulary for a
/// feature it does not implement. Keys the plugin does not own (shared widget captions
/// such as <c>dashboardCardProgress</c>) still fall through to the host localizer.
/// </summary>
internal static class CanvasStrings
{
    private static readonly Dictionary<string, Dictionary<string, string>> Table = new()
    {
        ["canvasEdit"] = new()
        {
            ["zh-CN"] = "编辑主页布局", ["en"] = "Edit home layout",
            ["ja"] = "ホーム配置を編集", ["zh-Hant"] = "編輯主頁版面",
        },
        ["canvasEditDone"] = new()
        {
            ["zh-CN"] = "完成布局编辑", ["en"] = "Done editing",
            ["ja"] = "編集を完了", ["zh-Hant"] = "完成版面編輯",
        },
        ["canvasEditHint"] = new()
        {
            ["zh-CN"] = "布局编辑中：拖动组件移动，右下角改大小，工具条调透明度或删除",
            ["en"] = "Editing: drag to move, corner to resize, toolbar for opacity or remove",
            ["ja"] = "編集中：ドラッグで移動、右下でサイズ変更、ツールバーで透明度か削除",
            ["zh-Hant"] = "版面編輯中：拖曳元件移動，右下角改大小，工具列調透明度或刪除",
        },
        ["canvasReset"] = new()
        {
            ["zh-CN"] = "恢复默认布局", ["en"] = "Reset to default layout",
            ["ja"] = "既定の配置に戻す", ["zh-Hant"] = "恢復預設版面",
        },
        ["canvasRemoveWidget"] = new()
        {
            ["zh-CN"] = "移除组件", ["en"] = "Remove widget",
            ["ja"] = "ウィジェットを削除", ["zh-Hant"] = "移除元件",
        },
        ["canvasOpacity"] = new()
        {
            ["zh-CN"] = "透明度", ["en"] = "Opacity",
            ["ja"] = "不透明度", ["zh-Hant"] = "透明度",
        },
        ["canvasAddWidget"] = new()
        {
            ["zh-CN"] = "添加组件", ["en"] = "Add widget",
            ["ja"] = "ウィジェットを追加", ["zh-Hant"] = "新增元件",
        },
        ["canvasEmptyHint"] = new()
        {
            ["zh-CN"] = "画布是空的，用下面的按钮添加组件。",
            ["en"] = "The canvas is empty. Add widgets with the buttons below.",
            ["ja"] = "キャンバスは空です。下のボタンで追加してください。",
            ["zh-Hant"] = "畫布是空的，用下面的按鈕新增元件。",
        },
        ["canvasInspectorNone"] = new()
        {
            ["zh-CN"] = "未选中组件", ["en"] = "No widget selected",
            ["ja"] = "ウィジェット未選択", ["zh-Hant"] = "未選取元件",
        },
        ["canvasInspectorTitle"] = new()
        {
            ["zh-CN"] = "组件设置", ["en"] = "Widget settings",
            ["ja"] = "ウィジェット設定", ["zh-Hant"] = "元件設定",
        },
        ["canvasWidgetProgress"] = new()
        {
            ["zh-CN"] = "项目进度", ["en"] = "Project progress",
            ["ja"] = "プロジェクト進捗", ["zh-Hant"] = "專案進度",
        },
        ["canvasWidgetTimeline"] = new()
        {
            ["zh-CN"] = "最新事件", ["en"] = "Latest events",
            ["ja"] = "最新イベント", ["zh-Hant"] = "最新事件",
        },
        ["canvasWidgetArchive"] = new()
        {
            ["zh-CN"] = "工程档案", ["en"] = "Engineering archive",
            ["ja"] = "プロジェクト記録", ["zh-Hant"] = "工程檔案",
        },
        ["canvasWidgetMonitor"] = new()
        {
            ["zh-CN"] = "硬件监控", ["en"] = "Hardware monitor",
            ["ja"] = "ハードウェア監視", ["zh-Hant"] = "硬體監控",
        },
        ["canvasWidgetCpu"] = new() { ["zh-CN"] = "CPU", ["en"] = "CPU", ["ja"] = "CPU", ["zh-Hant"] = "CPU" },
        ["canvasWidgetGpu"] = new() { ["zh-CN"] = "GPU", ["en"] = "GPU", ["ja"] = "GPU", ["zh-Hant"] = "GPU" },
        ["canvasWidgetMemory"] = new()
        {
            ["zh-CN"] = "内存", ["en"] = "Memory", ["ja"] = "メモリ", ["zh-Hant"] = "記憶體",
        },
        ["canvasWidgetClock"] = new()
        {
            ["zh-CN"] = "时钟", ["en"] = "Clock", ["ja"] = "時計", ["zh-Hant"] = "時鐘",
        },
        ["canvasWidgetNote"] = new()
        {
            ["zh-CN"] = "便签", ["en"] = "Note", ["ja"] = "メモ", ["zh-Hant"] = "便箋",
        },
        ["canvasNoteDefault"] = new()
        {
            ["zh-CN"] = "在这里写点什么", ["en"] = "Write something here",
            ["ja"] = "ここに入力", ["zh-Hant"] = "在這裡寫點什麼",
        },
        ["canvasMissingWidget"] = new()
        {
            ["zh-CN"] = "组件不可用：{0}", ["en"] = "Widget unavailable: {0}",
            ["ja"] = "ウィジェットを利用できません：{0}", ["zh-Hant"] = "元件無法使用：{0}",
        },
        ["canvasWidgetFailed"] = new()
        {
            ["zh-CN"] = "组件渲染失败", ["en"] = "Widget failed to render",
            ["ja"] = "ウィジェットの描画に失敗しました", ["zh-Hant"] = "元件繪製失敗",
        },
    };

    /// <summary>
    /// Build a localizer for the plugin: own strings first, then the host's table (for
    /// captions the canvas borrows, such as <c>dashboardCardProgress</c>).
    /// </summary>
    internal static Func<string, string> For(string language, Func<string, string> hostText) => key =>
    {
        if (Table.TryGetValue(key, out var byLanguage))
        {
            if (byLanguage.TryGetValue(language, out string? text) && text.Length > 0)
                return text;
            if (byLanguage.TryGetValue("zh-CN", out string? fallback))
                return fallback;
        }
        return hostText(key);
    };
}
