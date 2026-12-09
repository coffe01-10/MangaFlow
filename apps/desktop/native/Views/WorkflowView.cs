using System.Globalization;
using System.Net.Http;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using MangaFlow.Native.Controls;
using MangaFlow.Native.Services;

namespace MangaFlow.Native.Views;

/// <summary>
/// Workflow DAG studio. Nodes drag on a themed canvas with bezier edges;
/// drafts autosave debounced (800ms) with optimistic version, runs poll at 3s.
/// </summary>
public sealed partial class WorkflowView : WorkspaceView
{
    private const double NodeWidth = 224;
    // 端口锚点固定公式（首行中心 ≈ 节点顶部 70px、行距 25px）：只在布局完成前的
    // 初帧作回退使用（WorkflowNode.AnchorCache 为空时）。布局完成后锚点改用
    // TranslatePoint 实测的端口圆点位置（见 MeasureAnchors）——标题 TextWrapping
    // 换行会把端口区下推约 19px/行，纯公式会让连线端点脱离端口圆点（web 端
    // React Flow 从 Handle 实测 DOM 位置画边）。
    private const double PortRowTop = 70;
    private const double PortRowStep = 25;
    private readonly ComboBox workflowSelector = Selector("选择工作流", 250);
    private readonly Canvas canvas = new() { Background = FlowResource("Paper") };
    private readonly ScrollViewer canvasScroll = new();
    private readonly StackPanel library = new();
    private readonly StackPanel inspector = new();
    private readonly StackPanel runMonitor = new();
    private readonly TextBlock statusLine = new() { Foreground = FlowResource("Ink") };
    private readonly ComboBox scopeType = Selector("运行范围类型", 110);
    // PAGE 范围的所属章节；CHAPTER 范围隐藏。此前 PAGE 恒取 chapters[0]，
    // 多章项目无法对第 2+ 章的页面发起单页流程（对齐 web pageChapterId）。
    private readonly ComboBox scopeChapter = Selector("页面所属章节", 170);
    private readonly ComboBox scopeTarget = Selector("运行目标", 170);
    private readonly List<WorkflowNode> nodes = [];
    private readonly List<WorkflowEdge> edges = [];
    // 每条边两份 Path：可视层（2px 实线）+ 命中层（14px 透明加宽，解决细线难点中）
    private readonly Dictionary<string, (System.Windows.Shapes.Path Curve, System.Windows.Shapes.Path Hit)> edgePaths = new();
    private List<JsonElement> nodeTypes = [];
    private List<JsonElement> workflows = [];
    private List<JsonElement> textModels = [];    // /models 里 TEXT+structured_text 的模型（网页 textModels）
    private List<JsonElement> imageModels = [];   // /models 里 IMAGE+image_edit 的模型（审批时选择）
    private List<JsonElement> runRows = [];       // 运行历史：GET workflows/{id}/runs 原序（created_at 倒序）
    private List<ChapterItem> chapters = [];
    private List<PageItem> scopePages = [];
    private string pageChapterId = "";
    private int scopeLoadVersion;
    private bool suppressScopeEvents;
    private JsonElement current;
    private string workflowId = "";
    // #427: 画布当前图归属的工作流 id（version/current 与它同组提交）。快速切换时
    // workflowId 先行指向新选择，画布仍属旧工作流直到载入提交——PATCH 必须按画布
    // 归属配对 (graph, id)，绝不能按"当前 workflowId"发请求（否则 A 的图会写进 B）。
    private string canvasWorkflowId = "";
    // #427: 载入请求令牌（ScriptView.scriptLoadVersion 同款）：A→B→C 快速切换时
    // GET 响应可能乱序返回，迟到响应不得把画布翻回旧工作流。
    private int workflowLoadVersion;
    private int version;
    private WorkflowNode? selected;
    private readonly HashSet<WorkflowNode> selectedNodes = [];
    private string? selectedEdgeKey;
    private System.Windows.Shapes.Rectangle? boxSelect;
    private Point boxOrigin;
    private bool panning;
    private Point panOrigin;
    private double panOffsetX, panOffsetY;
    private readonly Canvas minimap = new() { Width = 168, Height = 110, IsHitTestVisible = true };
    private bool studioFullscreen;
    private Button? removeButton;                    // P2-2: 状态栏删除按钮，按选中状态禁用
    private readonly Dictionary<string, (double X, double Y)> draftPositions = new();
    private System.Timers.Timer? autosave;
    private int generation;
    private bool dragging;
    private double scale = 1;
    private System.Windows.Shapes.Path? pendingWire;   // 连线拖拽中的虚线预览
    private Action? cancelWire;                        // Escape 取消进行中的连线拖拽
    private readonly StackPanel runHistory = new();    // 属性面板下方的运行历史列表（轮询刷新不重建属性面板）
    private readonly StackPanel versionList = new();   // 发布版本列表（网页 inspector 的 versionList）
    private readonly StackPanel approvalQueue = new(); // 页脚审批队列（网页 footer 的 WAITING_APPROVAL 行）
    private static readonly (string Name, string Template)[] DefaultWorkflowTemplates =
    [
        ("单页生产流程", "manga_default"),
        ("整章导出流程", "chapter_export"),
    ];
    private string drawModel = "";                     // 审批时选择的图片模型（网页 drawModel 状态）
    private string drawResolution = "1K";              // 审批清晰度（网页 drawResolution 状态）
    private bool approving;                            // 审批动作防重入（网页 approveNode.isPending 禁用）
    private bool retrying;                             // FAILED 重试防重入（网页 retryRun.isPending 禁用）
    private bool restoring;                            // 恢复版本防重入（网页 restoreVersion.isPending）
    private bool retryCreatePending;
    private string createFailed = "";
    private List<JsonElement> publishedVersions = [];
    private bool versionsFailed;
    private int runsLoading;                           // LoadRunsAsync 防重入（3s 轮询上一轮未返回时跳过）
    private bool runsReloadRequested;                  // 在途 LoadRuns 期间的后续刷新请求

    public WorkflowView()
    {
        BuildStudio();
        canvasScroll.PreviewMouseWheel += (_, e) =>
        {
            if (HandleCanvasWheel(e.Delta, Keyboard.Modifiers)) e.Handled = true;
        };
        canvasScroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) ApplyView();
            else if (e.HorizontalChange != 0 || e.VerticalChange != 0) RenderMinimap();
        };
        PreviewKeyDown += OnStudioKeyDown;
        // 键盘纪律：Delete/Backspace/Escape 只在画布持有键盘焦点时生效。属性面板的
        // TextBox 不在画布视觉树下，输入时事件不会路由到画布，不会误删（对齐 web
        // 的 deleteKeyCode 只作用于 React Flow 选区）。
        canvas.Focusable = true;
        canvas.PreviewKeyDown += OnCanvasKeyDown;
        // 点空白画布 = 清空节点/连线选中并聚焦（节点、端口、连线处理器都会吞掉
        // 自己的点击，这里只剩空白区域的事件）
        canvas.MouseLeftButtonDown += OnCanvasPointerDown;
        canvasScroll.PreviewMouseDown += OnCanvasPanStart;
        canvasScroll.PreviewMouseMove += OnCanvasPanMove;
        canvasScroll.PreviewMouseUp += OnCanvasPanEnd;
    }

    private void OnCanvasKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // 取消进行中的连线拖拽；没有拖拽时不吞按键
            var active = cancelWire != null;
            cancelWire?.Invoke();
            if (active) e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Delete or Key.Back)) return;
        if (selectedEdgeKey != null)
        {
            DeleteSelectedEdge();
            e.Handled = true;
        }
        else if (selected != null || selectedNodes.Count > 0)
        {
            DeleteSelected();
            e.Handled = true;
        }
    }

    private void OnCanvasPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not Canvas) { FocusCanvas(); return; }
        if (Keyboard.Modifiers == ModifierKeys.Control) return;
        FocusCanvas();
        boxOrigin = e.GetPosition(canvas);
        boxSelect = new System.Windows.Shapes.Rectangle
        {
            Stroke = FlowResource("AccentInk"),
            StrokeThickness = 1,
            Fill = new SolidColorBrush(Color.FromArgb(40, 0xE7, 0xE2, 0xD7)),
        };
        Canvas.SetLeft(boxSelect, boxOrigin.X);
        Canvas.SetTop(boxSelect, boxOrigin.Y);
        canvas.Children.Add(boxSelect);
        canvas.CaptureMouse();
        canvas.MouseMove += OnBoxSelectMove;
        canvas.MouseLeftButtonUp += OnBoxSelectEnd;
        e.Handled = true;
    }

    private void OnBoxSelectMove(object sender, MouseEventArgs e)
    {
        if (boxSelect == null) return;
        var now = e.GetPosition(canvas);
        var x = Math.Min(boxOrigin.X, now.X);
        var y = Math.Min(boxOrigin.Y, now.Y);
        boxSelect.Width = Math.Abs(now.X - boxOrigin.X);
        boxSelect.Height = Math.Abs(now.Y - boxOrigin.Y);
        Canvas.SetLeft(boxSelect, x);
        Canvas.SetTop(boxSelect, y);
    }

    private void OnBoxSelectEnd(object sender, MouseButtonEventArgs e)
    {
        canvas.MouseMove -= OnBoxSelectMove;
        canvas.MouseLeftButtonUp -= OnBoxSelectEnd;
        canvas.ReleaseMouseCapture();
        var width = boxSelect?.Width ?? 0;
        var height = boxSelect?.Height ?? 0;
        if (boxSelect != null) canvas.Children.Remove(boxSelect);
        boxSelect = null;
        var now = e.GetPosition(canvas);
        if (width < 6 && height < 6)
        {
            ClearSelection();
            return;
        }
        var area = new Rect(Math.Min(boxOrigin.X, now.X), Math.Min(boxOrigin.Y, now.Y), width, height);
        selectedNodes.Clear();
        foreach (var node in nodes)
        {
            var box = new Rect(node.Position.X, node.Position.Y, NodeWidth, 140);
            if (area.IntersectsWith(box)) selectedNodes.Add(node);
        }
        selected = selectedNodes.LastOrDefault();
        foreach (var node in nodes) node.SetSelected(selectedNodes.Contains(node));
        ClearEdgeSelection();
        RenderInspector();
        RefreshCanvasButtons();
    }

    private void OnCanvasPanStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle && Keyboard.Modifiers != ModifierKeys.Alt && e.ChangedButton != MouseButton.Left) return;
        if (e.ChangedButton == MouseButton.Left && Keyboard.Modifiers != ModifierKeys.Alt && Keyboard.IsKeyDown(Key.Space) == false) return;
        panning = true;
        panOrigin = e.GetPosition(canvasScroll);
        panOffsetX = canvasScroll.HorizontalOffset;
        panOffsetY = canvasScroll.VerticalOffset;
        canvasScroll.CaptureMouse();
        e.Handled = true;
    }

    private void OnCanvasPanMove(object sender, MouseEventArgs e)
    {
        if (!panning) return;
        var now = e.GetPosition(canvasScroll);
        canvasScroll.ScrollToHorizontalOffset(panOffsetX - (now.X - panOrigin.X));
        canvasScroll.ScrollToVerticalOffset(panOffsetY - (now.Y - panOrigin.Y));
    }

    private void OnCanvasPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (!panning) return;
        panning = false;
        canvasScroll.ReleaseMouseCapture();
    }

    // 画布可能尚未挂进视觉树（如无头回归检查），此时 Focus 无效，跳过即可
    private void FocusCanvas()
    {
        if (canvas.IsLoaded) canvas.Focus();
    }

    private FrameworkElement BuildTopBar()
    {
        var bar = new Border
        {
            Background = FlowResource("Paper"),
            Padding = new Thickness(16, 10, 16, 10),
            BorderBrush = FlowResource("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var actions = new WrapPanel();
        actions.Children.Add(FlowAction("导出", (_, _) => ExportGraph(), "Compact", light: true));
        actions.Children.Add(FlowAction("导入", async (_, _) => await ImportGraphAsync(), "Compact", light: true));
        actions.Children.Add(FlowAction("保存", async (_, _) => await SaveNowAsync(), "Compact", light: true));
        actions.Children.Add(FlowAction("校验", async (_, _) => await ValidateAsync(), "Compact", light: true));
        actions.Children.Add(FlowAction("发布", async (_, _) => await PublishAsync(), "CompactInk", light: true));
        actions.Children.Add(BuildViewMenu());
        focusButton = FlowAction("专注模式", (_, _) => ToggleFocusMode());
        focusButton.ToolTip = "收起导航和辅助面板 · Ctrl+Shift+Enter；Esc 恢复";
        actions.Children.Add(focusButton);
        fullscreenButton = FlowAction("全屏", (_, _) => ToggleStudioFullscreen());
        fullscreenButton.ToolTip = "全屏显示流程编排 · F11；Esc 退出";
        actions.Children.Add(fullscreenButton);
        workflowSelector.Style = (Style)Application.Current.FindResource(typeof(ComboBox));
        workflowSelector.Width = 230; workflowSelector.MinHeight = 34; workflowSelector.Height = 34;
        var title = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "流程编排", Foreground = new SolidColorBrush(Color.FromRgb(154, 73, 58)),
            FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(workflowSelector);
        bar.Child = new PageHeading(title, actions);
        workflowSelector.SelectionChanged += async (_, _) =>
        {
            if (workflowSelector.SelectedItem is ComboBoxItem { Tag: string id } && id != workflowId)
            {
                // #342 补齐（与 ConfirmLeaveAsync 同款纪律）：先停掉武装中的防抖
                // 计时器再 flush。否则 flush 响应在途时计时器到期，回调的身份检查
                // 读到的仍是旧 workflowId/version（切换还没越过 await），会把同一份
                // 草稿按同版本号 PATCH 第二次（生产环境表现为伪 409）。
                autosave?.Stop();
                // #427: 在任何 await 之前提交新 id。旧顺序把 workflowId = id 放在
                // await SaveNowAsync() 之后：处理器悬挂在 flush 期间发生第二次切换，
                // 后一个处理器读到旧 workflowId、其排进保存链的 flush（target 为空）
                // 轮到执行时按"当前 workflowId"发 PATCH——此刻 id 已被前一个处理器
                // 改成 B、画布却还是 A 的图 → A 的图 PATCH 进 workflows/B（两个新
                // 工作流版本恰好相同时后端 CAS 也拦不住）。离场 flush 必须点名离开
                // 的工作流，保存核按画布归属配对 (graph, id)（SaveNowCoreAsync）。
                var leaving = workflowId;
                workflowId = id;
                if (!await SaveNowAsync(leaving))
                {
                    // 离场 flush 失败：原工作流草稿还没落盘，绝不能切走（Load 会用
                    // 服务端旧图覆盖画布）。回滚选择与目标 id，重新武装防抖，草稿
                    // 原样保留在画布上等下一次保存。
                    workflowId = leaving;
                    SelectWorkflowItem(leaving);
                    ScheduleSave();
                    statusLine.Text = "切换已取消：当前工作流草稿保存未完成，请重试保存后再切换";
                    return;
                }
                await LoadWorkflowAsync(id);
            }
        };
        return bar;
    }

    // 程序化回选不重入切换处理器：处理器首行就用 `id != workflowId` 挡住回选
    // 自身（此刻 workflowId 已回滚为 leaving，条件为假）。
    private void SelectWorkflowItem(string id)
    {
        foreach (var item in workflowSelector.Items.OfType<ComboBoxItem>())
            if ((string?)item.Tag == id) { workflowSelector.SelectedItem = item; return; }
    }

    private FrameworkElement BuildRunner()
    {
        var bar = new Border
        {
            Background = FlowResource("PaperDeep"),
            BorderBrush = FlowResource("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 9, 16, 9),
        };
        var actions = new WrapPanel();
        runNodeButton = FlowAction("运行节点", async (_, _) => await RunAsync([SelectedId()], [SelectedId()]), "Compact");
        runFromButton = FlowAction("从这里运行", async (_, _) => await RunAsync([SelectedId()], []), "Compact");
        runFromButton.Margin = new Thickness(6, 0, 0, 0);
        var runAll = FlowAction("运行工作流", async (_, _) => await RunAsync([], []), "CompactInk");
        runAll.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(runNodeButton);
        actions.Children.Add(runFromButton);
        actions.Children.Add(runAll);
        scopeType.Items.Add(new ComboBoxItem { Tag = "CHAPTER", Content = "章节" });
        scopeType.Items.Add(new ComboBoxItem { Tag = "PAGE", Content = "页面" });
        scopeType.SelectedIndex = 0;
        scopeType.SelectionChanged += async (_, _) =>
        {
            if (suppressScopeEvents) return;
            await LoadScopeTargetsAsync();
        };
        scopeChapter.Margin = new Thickness(8, 0, 0, 0);
        scopeChapter.Visibility = Visibility.Collapsed;
        scopeChapter.SelectionChanged += async (_, _) =>
        {
            if (suppressScopeEvents) return;
            pageChapterId = (scopeChapter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            await LoadPageTargetsAsync();
        };
        var scopeRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = "运行范围  ", VerticalAlignment = VerticalAlignment.Center, Foreground = FlowResource("Ink"), FontSize = 12 };
        scopeRow.Children.Add(label);
        scopeRow.Children.Add(scopeType);
        scopeRow.Children.Add(scopeChapter);
        scopeTarget.Margin = new Thickness(8, 0, 0, 0);
        scopeRow.Children.Add(scopeTarget);
        runMonitor.Margin = new Thickness(12, 0, 0, 0);
        scopeRow.Children.Add(runMonitor);
        // 审批队列挂在页脚（网页 footer 的 WAITING_APPROVAL 行）：有等待确认的
        // 节点时出现模型/清晰度选择与「确认继续」，为空时不占高度。
        var content = new StackPanel();
        content.Children.Add(new PageHeading(scopeRow, actions));
        approvalQueue.Margin = new Thickness(0, 4, 0, 0);
        content.Children.Add(approvalQueue);
        bar.Child = content;
        return bar;
    }

    public override async void Activate(WorkspaceContext context)
    {
        base.Activate(context);
        // 作用域守卫（net10 迟到失败窗口，StoryboardView.Activate 同款）：跨项目
        // 切换续新 CTS 后，上一轮激活的迟到失败不得画进新项目。
        var requestLifetime = lifetime;
        try
        {
            var typesTask = Api.SendAsync("workflow-node-types", cancellation: lifetime.Token);
            var workflowsTask = Api.SendAsync($"projects/{ProjectId}/workflows", cancellation: lifetime.Token);
            var chaptersTask = Api.SendAsync($"projects/{ProjectId}/chapters", cancellation: lifetime.Token);
            await Task.WhenAll(typesTask, workflowsTask, chaptersTask);
            if (lifetime.Token.IsCancellationRequested || !ReferenceEquals(requestLifetime, lifetime)) return;
            nodeTypes = (await typesTask).EnumerateArray().ToList();
            workflows = (await workflowsTask).EnumerateArray().ToList();
            chapters = (await chaptersTask).EnumerateArray().Select(ChapterItem.From).ToList();
            await LoadModelsAsync();
            RenderLibrary();
            FillWorkflowSelector();
            if (workflows.Count == 0)
                await CreateDefaultWorkflowsAsync(DefaultWorkflowTemplates);
            if (workflows.Count == 0)
            {
                statusLine.Text = createFailed.Length > 0 ? createFailed : "尚未创建工作流";
                UpdateCreateFailedUi();
                return;
            }
            var targetId = workflowId;
            var target = workflows.FirstOrDefault(w => w.Text("id") == targetId);
            if (target.ValueKind != JsonValueKind.Object)
                target = workflows.FirstOrDefault(w => w.Text("name") == DefaultWorkflowTemplates[0].Name);
            if (target.ValueKind != JsonValueKind.Object) target = workflows[0];
            // #427: 先提交 id 再拨选择器（ScriptView/StoryboardView 的 Activate 同款
            // 纪律）：SelectionChanged 处理器的 id != workflowId 检查保持静默，由
            // Activate 自己恰好载入一次。旧顺序先拨 SelectedItem（处理器先行载入
            // 一次）再自行载入——每次激活双倍 GET，迟到的第一份纯属浪费。
            workflowId = target.Text("id");
            foreach (var item in workflowSelector.Items.OfType<ComboBoxItem>())
                if ((string?)item.Tag == workflowId) { workflowSelector.SelectedItem = item; break; }
            await LoadWorkflowAsync(workflowId);
            await LoadScopeTargetsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!ReferenceEquals(requestLifetime, lifetime) || lifetime.Token.IsCancellationRequested) return;
            statusLine.Text = $"无法载入项目工作流：{error.Message}";
        }
    }

    private void FillWorkflowSelector()
    {
        workflowSelector.Items.Clear();
        foreach (var workflow in workflows)
            workflowSelector.Items.Add(new ComboBoxItem { Tag = workflow.Text("id"), Content = workflow.Text("name") });
    }

    private async Task CreateDefaultWorkflowsAsync(IReadOnlyList<(string Name, string Template)> missing)
    {
        if (missing.Count == 0)
        {
            createFailed = "";
            UpdateCreateFailedUi();
            return;
        }
        var tasks = missing.Select(async template =>
        {
            try
            {
                var created = await Api.SendAsync($"projects/{ProjectId}/workflows", HttpMethod.Post,
                    new { name = template.Name, template = template.Template, description = "" },
                    cancellation: lifetime.Token);
                return (template.Name, created, (string?)null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                return (template.Name, default(JsonElement), error.Message);
            }
        });
        (string Name, JsonElement Created, string? Error)[] results;
        try
        {
            results = await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        foreach (var item in results)
        {
            if (item.Error != null || item.Created.ValueKind != JsonValueKind.Object) continue;
            if (workflows.Any(row => row.Text("id") == item.Created.Text("id"))) continue;
            workflows.Add(item.Created);
            workflowSelector.Items.Add(new ComboBoxItem { Tag = item.Created.Text("id"), Content = item.Created.Text("name") });
        }
        var failures = results.Where(item => item.Error != null).Select(item => item.Error!).ToList();
        createFailed = failures.Count == 0
            ? ""
            : $"部分默认工作流创建失败：{string.Join("；", failures)}。点击「重试创建」只会补建缺失的流程。";
        if (createFailed.Length > 0) statusLine.Text = createFailed;
        UpdateCreateFailedUi();
    }

    private async Task RetryCreateMissingWorkflowsAsync()
    {
        if (retryCreatePending) return;
        retryCreatePending = true;
        UpdateCreateFailedUi();
        try
        {
            JsonElement list;
            try
            {
                list = await Api.SendAsync($"projects/{ProjectId}/workflows", cancellation: lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                createFailed = $"工作流列表刷新失败：{error.Message.Split('\n')[0]}。请重试。";
                statusLine.Text = createFailed;
                UpdateCreateFailedUi();
                return;
            }
            workflows = list.EnumerateArray().ToList();
            FillWorkflowSelector();
            var existing = workflows.Select(row => row.Text("name")).ToHashSet();
            var missing = DefaultWorkflowTemplates.Where(template => !existing.Contains(template.Name)).ToList();
            if (missing.Count == 0)
            {
                createFailed = "";
                UpdateCreateFailedUi();
            }
            else await CreateDefaultWorkflowsAsync(missing);
            if (workflows.Count == 0 || lifetime.Token.IsCancellationRequested) return;
            if (workflowId.Length == 0 || workflows.All(row => row.Text("id") != workflowId))
            {
                var preferred = workflows.FirstOrDefault(row => row.Text("name") == DefaultWorkflowTemplates[0].Name);
                if (preferred.ValueKind != JsonValueKind.Object) preferred = workflows[0];
                workflowId = preferred.Text("id");
                SelectWorkflowItem(workflowId);
                await LoadWorkflowAsync(workflowId);
                await LoadScopeTargetsAsync();
            }
        }
        finally
        {
            retryCreatePending = false;
            UpdateCreateFailedUi();
        }
    }

    private void UpdateCreateFailedUi()
    {
        if (retryCreateButton == null) return;
        retryCreateButton.Visibility = createFailed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        retryCreateButton.IsEnabled = !retryCreatePending;
    }

    private async Task LoadScopeTargetsAsync()
    {
        // SelectionChanged 的 async 链路：未捕获异常会崩进程
        if (suppressScopeEvents) return;
        try
        {
            var isPageScope = (scopeType.SelectedItem as ComboBoxItem)?.Tag as string == "PAGE";
            scopeChapter.Visibility = isPageScope ? Visibility.Visible : Visibility.Collapsed;
            if (!isPageScope)
            {
                scopeLoadVersion++;
                FillChapterTargets();
                return;
            }
            RebuildPageChapterSelector();
            await LoadPageTargetsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            scopeTarget.SelectedItem = null;
            statusLine.Text = $"运行范围读取失败：{error.Message}";
        }
    }

    private void FillChapterTargets()
    {
        scopeTarget.Items.Clear();
        foreach (var chapter in chapters)
            scopeTarget.Items.Add(new ComboBoxItem { Tag = chapter.Id, Content = $"第 {chapter.Ordinal} 章 · {chapter.Title}" });
        if (scopeTarget.Items.Count > 0) scopeTarget.SelectedIndex = 0;
    }

    private void RebuildPageChapterSelector()
    {
        suppressScopeEvents = true;
        try
        {
            scopeChapter.Items.Clear();
            foreach (var chapter in chapters)
                scopeChapter.Items.Add(new ComboBoxItem { Tag = chapter.Id, Content = $"第 {chapter.Ordinal} 章 · {chapter.Title}" });
            var keep = pageChapterId.Length > 0 && chapters.Any(chapter => chapter.Id == pageChapterId)
                ? pageChapterId
                : chapters.FirstOrDefault()?.Id ?? "";
            pageChapterId = keep;
            foreach (var item in scopeChapter.Items.OfType<ComboBoxItem>())
                if ((string?)item.Tag == keep) { scopeChapter.SelectedItem = item; break; }
        }
        finally
        {
            suppressScopeEvents = false;
        }
    }

    private async Task LoadPageTargetsAsync()
    {
        // 作用域守卫：跨项目切换空档里旧激活的页目标迟到失败不写状态条。
        var requestLifetime = lifetime;
        try
        {
            var chapterId = (scopeChapter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            pageChapterId = chapterId;
            var load = ++scopeLoadVersion;
            scopeTarget.Items.Clear();
            scopePages = [];
            if (chapterId.Length == 0) return;
            var rows = await Api.SendAsync($"chapters/{chapterId}/pages", cancellation: lifetime.Token);
            if (load != scopeLoadVersion || lifetime.Token.IsCancellationRequested
                || !ReferenceEquals(requestLifetime, lifetime)) return;
            if ((scopeType.SelectedItem as ComboBoxItem)?.Tag as string != "PAGE") return;
            if ((scopeChapter.SelectedItem as ComboBoxItem)?.Tag as string != chapterId) return;
            scopePages = rows.EnumerateArray().Select(PageItem.From).ToList();
            foreach (var page in scopePages)
                scopeTarget.Items.Add(new ComboBoxItem { Tag = page.Id, Content = $"第 {page.PageNumber} 页" });
            if (scopeTarget.Items.Count > 0) scopeTarget.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if ((scopeChapter.SelectedItem as ComboBoxItem)?.Tag as string != pageChapterId) return;
            if (!ReferenceEquals(requestLifetime, lifetime) || lifetime.Token.IsCancellationRequested) return;
            scopeTarget.SelectedItem = null;
            statusLine.Text = $"运行范围读取失败：{error.Message}";
        }
    }

    // 模型目录独立加载（网页的 models 查询也是独立 staleTime 查询）：失败只让
    // 检查器下拉退化为 auto 选项、审批选不到模型，不阻断工作流载入。
    private async Task LoadModelsAsync()
    {
        // 作用域守卫：跨项目切换空档里旧激活的模型目录迟到失败不写状态条。
        var requestLifetime = lifetime;
        try
        {
            var rows = await Api.SendAsync("models", cancellation: lifetime.Token);
            if (lifetime.Token.IsCancellationRequested || !ReferenceEquals(requestLifetime, lifetime)) return;
            textModels = rows.EnumerateArray()
                .Where(m => m.Text("model_type") == "TEXT" && HasOperation(m, "structured_text")).ToList();
            imageModels = rows.EnumerateArray()
                .Where(m => m.Text("model_type") == "IMAGE" && HasOperation(m, "image_edit")).ToList();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!ReferenceEquals(requestLifetime, lifetime) || lifetime.Token.IsCancellationRequested) return;
            textModels = [];
            imageModels = [];
            statusLine.Text = $"模型目录读取失败：{error.Message.Split('\n')[0]}";
        }
    }

    private static bool HasOperation(JsonElement model, string operation) =>
        model.Array("operations").Any(item => item.ToString() == operation);

    // 对齐网页 selectedTextModels：TEXT+structured_text 模型里保留「已启用且显示」
    // 或当前绑定别名的模型（creatorVisibleModels：隐藏模型不失效已绑定值），
    // quality.inspect 节点还要求 multimodal_analysis 能力。
    private IEnumerable<JsonElement> VisibleTextModels(WorkflowNode node, string currentAlias)
    {
        foreach (var model in textModels)
        {
            if (node.Type == "quality.inspect" && !HasOperation(model, "multimodal_analysis")) continue;
            if (model.Flag("enabled") && model.Flag("display_enabled")
                || model.Text("logical_alias") == currentAlias)
                yield return model;
        }
    }

    private void RenderLibrary()
    {
        library.Children.Clear();
        string? currentCategory = null;
        foreach (var type in nodeTypes)
        {
            var category = type.Text("category");
            if (category != currentCategory)
            {
                currentCategory = category;
                var label = new TextBlock
                {
                    Text = category switch { "INPUT" => "输入", "AGENT" => "智能处理", "CONTROL" => "控制", "OUTPUT" => "生成与输出", _ => category },
                    FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(2, 10, 0, 4),
                    Foreground = FlowResource("Muted"),
                };
                library.Children.Add(label);
            }
            // 节点目录的展示名字段是 label（node_type_catalog）；display_name 是历史键，
            // 缺失时库列表只剩描述，与 AddNode（2073b99a）同一处坑。
            var displayName = type.Text("label", type.Text("display_name"));
            var button = new Button
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = displayName, FontWeight = FontWeights.Bold, FontSize = 13, Foreground = FlowResource("Ink"), TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = type.Text("description"), FontSize = 12, Foreground = FlowResource("Muted"), TextWrapping = TextWrapping.Wrap },
                    },
                },
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = FlowResource("Surface"),
                BorderBrush = FlowResource("LineDark"),
                Foreground = FlowResource("Ink"),
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(10, 8, 10, 8),
            };
            button.Style = (Style)FindResource("FlowButton");
            button.ContentTemplate = null;
            button.Click += (_, _) => AddNode(type);
            library.Children.Add(button);
        }
    }

    private async Task LoadWorkflowAsync(string? targetId = null)
    {
        var requestedId = targetId ?? workflowId;
        // #427: 载入请求序号（ScriptView.scriptLoadVersion 同款）：A→B→C 快速切换时
        // 两个 GET 的响应可能乱序返回，迟到响应若照常落地会把画布翻回旧工作流，而
        // workflowId 已指向新工作流——下一次编辑的 ScheduleSave 就会把旧图 PATCH 进
        // 新工作流（版本恰好相等时后端 CAS 也拦不住）。非最新请求的响应整份丢弃。
        var requestVersion = ++workflowLoadVersion;
        publishedVersions = [];
        versionsFailed = false;
        RenderVersionList();
        // 作用域守卫（net10 迟到失败窗口）：跨项目切换空档里的旧激活失败不写状态条。
        var requestLifetime = lifetime;
        try
        {
            var loaded = await Api.SendAsync($"workflows/{requestedId}", cancellation: lifetime.Token);
            if (requestVersion != workflowLoadVersion || lifetime.Token.IsCancellationRequested
                || !ReferenceEquals(requestLifetime, lifetime)) return;
            // 提交块：画布归属、当前选择、版本号与 current 同组落地（都在 UI 线程，
            // 中间无 await），三者永不描述不同的工作流。
            CommitLoadedWorkflow(loaded, requestedId);
            _ = LoadRunsAsync();
            _ = LoadVersionsAsync(requestedId, requestVersion);
        }
         catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!ReferenceEquals(requestLifetime, lifetime) || lifetime.Token.IsCancellationRequested) return;
            // 载入失败时画布仍是旧工作流的图（canvasWorkflowId 未动）。调用方在
            // await 之前已把 workflowId/选择器拨到新工作流：不回滚的话防抖回调的
            // 身份检查（armed == workflowId == canvasWorkflowId）从此恒假，画布上
            // 的后续编辑被静默丢弃；发布/校验/运行也会打到画布之外的错误目标。
            // 与切换 flush 失败路径（BuildToolbar 的回滚）对称。仅在失败的是最新
            // 请求时回滚——A→B→C 快速切换里 B 的失败不该打扰在途的 C。
            if (requestVersion == workflowLoadVersion && canvasWorkflowId.Length > 0 && workflowId != canvasWorkflowId)
            {
                workflowId = canvasWorkflowId;
                SelectWorkflowItem(canvasWorkflowId);
                statusLine.Text = $"工作流载入失败：{error.Message.Split('\n')[0]}；已停留在当前画布对应的工作流";
                _ = LoadVersionsAsync(canvasWorkflowId, workflowLoadVersion);
            }
            else
                statusLine.Text = $"工作流载入失败：{error.Message.Split('\n')[0]}";
        }
    }

    private void CommitLoadedWorkflow(JsonElement loaded, string requestedId)
    {
        current = loaded;
        validationValue.Text = "未校验";
        workflowId = requestedId;
        canvasWorkflowId = requestedId;
        version = current.Number("version");
        nodes.Clear();
        edges.Clear();
        draftPositions.Clear();
        selected = null;
        selectedEdgeKey = null;
        // 旧工作流的选中集合不可跨工作流存活：新图重建后同样只剩"不可见选中"。
        selectedNodes.Clear();
        var graph = current.Element("draft_graph");
        foreach (var row in graph.Array("nodes"))
        {
            var node = WorkflowNode.From(row);
            nodes.Add(node);
            AttachNodeHandlers(node);
        }
        foreach (var row in graph.Array("edges"))
            edges.Add(new WorkflowEdge(
                row.Text("source_node"), row.Text("source_port"),
                row.Text("target_node"), row.Text("target_port")));
        history.Clear();
        historyIndex = 0;
        PushHistory(Snapshot("基线"));
        RenderCanvas();
        RenderInspector();
        UpdateStatus("已保存");
    }

    private async Task LoadVersionsAsync(string workflow, int requestVersion)
    {
        var requestLifetime = lifetime;
        try
        {
            var rows = await Api.SendAsync($"workflows/{workflow}/versions", cancellation: lifetime.Token);
            if (requestVersion != workflowLoadVersion || lifetime.Token.IsCancellationRequested
                || !ReferenceEquals(requestLifetime, lifetime)) return;
            if (workflow != canvasWorkflowId) return;
            publishedVersions = rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray().ToList() : [];
            versionsFailed = false;
            RenderVersionList();
            UpdatePublishedMetric();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (requestVersion != workflowLoadVersion || workflow != canvasWorkflowId
                || !ReferenceEquals(requestLifetime, lifetime) || lifetime.Token.IsCancellationRequested) return;
            publishedVersions = [];
            versionsFailed = true;
            RenderVersionList();
            publishedValue.Text = "读取失败";
            if (createFailed.Length == 0)
                statusLine.Text = $"发布版本列表读取失败：{error.Message.Split('\n')[0]}";
        }
    }

    private void RenderVersionList()
    {
        versionList.Children.Clear();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        header.Children.Add(new TextBlock
        {
            Text = "发布版本", FontSize = 12,
            Foreground = FlowResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var count = new TextBlock
        {
            Text = versionsFailed ? "读取失败" : publishedVersions.Count.ToString(),
            FontSize = 12, FontWeight = FontWeights.SemiBold,
            Foreground = FlowResource("Ink"),
        };
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(count);
        versionList.Children.Add(header);
        if (versionsFailed)
        {
            versionList.Children.Add(new TextBlock
            {
                Text = "发布版本列表读取失败，请稍后重试",
                Foreground = FlowResource("Muted"),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6),
            });
            var retry = FlowAction("重试", async (_, _) =>
            {
                if (canvasWorkflowId.Length == 0) return;
                await LoadVersionsAsync(canvasWorkflowId, workflowLoadVersion);
            }, "Compact");
            System.Windows.Automation.AutomationProperties.SetName(retry, "重试发布版本");
            versionList.Children.Add(retry);
            return;
        }
        foreach (var row in publishedVersions.Take(4))
        {
            var id = row.Text("id");
            var revision = row.Number("revision");
            var time = DateTimeOffset.TryParse(row.Text("published_at"), out var date)
                ? date.ToLocalTime().ToString("yyyy/M/d HH:mm:ss") : "";
            var button = FlowAction($"V{revision}", async (_, _) => await RestoreVersionAsync(id, revision), "Compact");
            button.IsEnabled = !restoring;
            System.Windows.Automation.AutomationProperties.SetName(button, $"V{revision}");
            button.Margin = new Thickness(0, 4, 0, 0);
            versionList.Children.Add(button);
            if (time.Length > 0)
                versionList.Children.Add(new TextBlock
                {
                    Text = time, FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
                    Foreground = FlowResource("Muted"),
                });
        }
    }

    private async Task RestoreVersionAsync(string versionId, int revision)
    {
        if (restoring || versionId.Length == 0) return;
        var message = $"用发布版本 V{revision} 覆盖当前草稿？未保存的草稿修改会丢失。";
        var confirm = RestoreConfirmOverride is { } prompt
            ? await prompt(message)
            : Host != null && new ConfirmDialog(Host, "恢复版本", message, "恢复", danger: true).ShowDialog() == true;
        if (!confirm) return;
        restoring = true;
        RenderVersionList();
        var restoreFor = canvasWorkflowId;
        var restoreToken = workflowLoadVersion;
        var pending = autosave is { Enabled: true };
        autosave?.Stop();
        // #810: 恢复 POST 之前先排干保存链——排队中的恢复前 PATCH 若在恢复请求
        // 的 await 窗口里才执行，它快照的是恢复前画布，且 version 可能已被 409
        // 刷新同步到恢复后的值，这次迟到 PATCH 就会原样覆盖刚恢复的草稿。排干
        // 后旧编辑先落盘（保留在历史里），恢复再整体替换。链内失败已被吞掉
        // （SaveAfterAsync），这里不会因前次保存失败而中断恢复。
        await saveChain;
        var succeeded = false;
        try
        {
            var restored = await Api.SendAsync($"workflow-versions/{versionId}/restore", HttpMethod.Post,
                new { version }, cancellation: lifetime.Token);
            if (restoreToken != workflowLoadVersion || restoreFor != canvasWorkflowId) return;
            CommitLoadedWorkflow(restored, restoreFor);
            succeeded = true;
            statusLine.Text = $"已恢复发布版本到草稿（V{version}）";
            _ = LoadRunsAsync();
            _ = LoadVersionsAsync(restoreFor, restoreToken);
        }
        catch (OperationCanceledException) { }
        catch (ApiException conflict) when (conflict.Status == 409)
        {
            if (restoreFor == canvasWorkflowId)
                await RefreshWorkflowVersionAsync(restoreFor);
            statusLine.Text = conflict.Message.Split('\n')[0];
            if (Host != null)
                MessageBox.Show(Host, conflict.Message, "恢复版本失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            statusLine.Text = $"恢复版本失败：{error.Message.Split('\n')[0]}";
            if (Host != null)
                MessageBox.Show(Host, error.Message, "恢复版本失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            restoring = false;
            // 恢复失败（含 409）时画布仍是用户编辑中的图：必须重臂防抖，否则待存
            // 编辑从此无人落盘。成败只认 succeeded 标志——409 分支的状态行首行是
            // ApiClient 统一前缀"数据已变化或操作条件不满足…"，按文本嗅探"失败"
            // 永远为假，曾经导致防抖被永久解除武装后静默丢编辑。
            if (pending && !succeeded && restoreToken == workflowLoadVersion && restoreFor == canvasWorkflowId)
                ScheduleSave();
            RenderVersionList();
        }
    }

    private void RenderCanvas()
    {
        canvas.Children.Clear();
        edgePaths.Clear();
        // 选中键可能指向已被 Undo/删节点移除的边，重建前先收敛掉悬空引用
        if (selectedEdgeKey != null && edges.All(e => EdgeKey(e) != selectedEdgeKey)) selectedEdgeKey = null;
        var nodesById = new Dictionary<string, WorkflowNode>(nodes.Count, StringComparer.Ordinal);
        foreach (var node in nodes) nodesById.TryAdd(node.Id, node);
        foreach (var edge in edges)
        {
            if (!nodesById.TryGetValue(edge.Source, out var from)
                || !nodesById.TryGetValue(edge.Target, out var to)) continue;
            var geometry = EdgeGeometry(from, edge.SourcePort, to, edge.TargetPort);
            if (geometry == null) continue;   // 端口 id 漂移（P3b）：宁可少画不可画错
            var curve = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Stroke = new SolidColorBrush(Color.FromRgb(0x77, 0x84, 0x7C)),
                StrokeThickness = 2,
                IsHitTestVisible = false,   // 点击交给下方加宽的命中层
            };
            // 命中层：透明加宽描边，解决 2px 细线几乎点不中的问题；Tag 携带边模型
            var hit = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Stroke = Brushes.Transparent,
                StrokeThickness = 14,
                Cursor = Cursors.Hand,
                Tag = edge,
            };
            hit.MouseLeftButtonDown += (_, me) =>
            {
                me.Handled = true;   // 不冒泡成空白画布点击
                SelectEdge(edge);
            };
            var key = EdgeKey(edge);
            if (key == selectedEdgeKey) ApplyEdgeSelection(curve, true);
            edgePaths[key] = (curve, hit);
            canvas.Children.Add(curve);
            canvas.Children.Add(hit);
        }
        foreach (var node in nodes)
        {
            Canvas.SetLeft(node.Element, node.Position.X);
            Canvas.SetTop(node.Element, node.Position.Y);
            canvas.Children.Add(node.Element);
        }
        if (nodes.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "画布为空。从左侧节点库添加节点，或创建工作流时选择模板。",
                Foreground = FlowResource("Muted"),
                FontSize = 13,
            };
            Canvas.SetLeft(hint, 40);
            Canvas.SetTop(hint, 40);
            canvas.Children.Add(hint);
        }
        ApplyView();
        RefreshDeleteButton();   // 重建会收敛悬空的 selectedEdgeKey，按钮态随之刷新
        RefreshCanvasButtons();
    }

    private void RenderMinimap()
    {
        var viewport = canvasScroll.ViewportWidth > 0 && canvasScroll.ViewportHeight > 0 && scale > 0
            ? new Rect(canvasScroll.HorizontalOffset / scale, canvasScroll.VerticalOffset / scale,
                canvasScroll.ViewportWidth / scale, canvasScroll.ViewportHeight / scale)
            : Rect.Empty;
        DrawMinimap(viewport);
    }

    private void DrawMinimap(Rect viewport)
    {
        minimap.Children.Clear();
        miniScale = 0;
        if (nodes.Count == 0 && viewport.IsEmpty) return;
        var minX = nodes.Count > 0 ? nodes.Min(n => n.Position.X) : viewport.Left;
        var maxX = nodes.Count > 0 ? nodes.Max(n => n.Position.X + NodeWidth) : viewport.Right;
        var minY = nodes.Count > 0 ? nodes.Min(n => n.Position.Y) : viewport.Top;
        // 节点小卡片以顶部坐标定位；视口加入包络后，当前视图框始终完整可见。
        // 无视口尺寸的离屏场景仍按节点顶部居中，保持点击导航的几何契约。
        var maxY = nodes.Count > 0 ? nodes.Max(n => n.Position.Y) : viewport.Bottom;
        if (!viewport.IsEmpty)
        {
            minX = Math.Min(minX, viewport.Left);
            maxX = Math.Max(maxX, viewport.Right);
            minY = Math.Min(minY, viewport.Top);
            maxY = Math.Max(maxY, viewport.Bottom);
        }
        var spanX = Math.Max(200, maxX - minX);
        var spanY = Math.Max(200, maxY - minY);
        var sx = (minimap.Width - 8) / spanX;
        var sy = (minimap.Height - 8) / spanY;
        var s = Math.Min(sx, sy);
        // 等比缩放后短轴方向必有留白：不平移到居中，宽流程图会整条挤在左上
        // 角，小地图大半空白。OnMinimapNavigate 的反算必须用同一个原点。
        var ox = Math.Max(4, (minimap.Width - (maxX - minX) * s) / 2);
        var oy = Math.Max(4, (minimap.Height - (maxY - minY) * s) / 2);
        foreach (var node in nodes)
        {
            var tone = node.Type.StartsWith("source.") ? Color.FromRgb(0x39, 0x7B, 0x68)
                : node.Type.StartsWith("control.") ? Color.FromRgb(0xB7, 0x7C, 0x26)
                : node.Type.StartsWith("generator.") || node.Type.StartsWith("output.") ? Color.FromRgb(0xB9, 0x47, 0x35)
                : node.Type.StartsWith("quality.") ? Color.FromRgb(0x78, 0x62, 0xA4)
                : Color.FromRgb(0x32, 0x6B, 0x91);
            var dot = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(6, NodeWidth * s),
                Height = Math.Max(5, Math.Min(10, 100 * s)),
                Fill = new SolidColorBrush(Color.FromArgb(55, tone.R, tone.G, tone.B)),
                Stroke = new SolidColorBrush(tone),
                StrokeThickness = 1.5,
            };
            Canvas.SetLeft(dot, ox + (node.Position.X - minX) * s);
            Canvas.SetTop(dot, oy + (node.Position.Y - minY) * s);
            minimap.Children.Add(dot);
        }
        if (!viewport.IsEmpty)
        {
            var frame = new System.Windows.Shapes.Rectangle
            {
                Width = viewport.Width * s,
                Height = viewport.Height * s,
                Stroke = FlowResource("AccentInk"),
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(28, 154, 73, 58)),
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
                Tag = "current-viewport",
            };
            Canvas.SetLeft(frame, ox + (viewport.Left - minX) * s);
            Canvas.SetTop(frame, oy + (viewport.Top - minY) * s);
            minimap.Children.Add(frame);
        }
        // 反算式 x = miniOriginX + (point.X - 4) / s：代回可得 flow x = minX + (point.X - ox) / s，
        // 恰为色块摆放的正向映射，保证点击色块本身即居中该节点。
        miniOriginX = minX + (4 - ox) / s;
        miniOriginY = minY + (4 - oy) / s;
        miniScale = s;
    }

    private double miniOriginX, miniOriginY, miniScale;

    private void OnMinimapNavigate(object sender, MouseButtonEventArgs e)
    {
        if (miniScale <= 0) return;
        var point = e.GetPosition(minimap);
        var x = miniOriginX + (point.X - 4) / miniScale;
        var y = miniOriginY + (point.Y - 4) / miniScale;
        canvasScroll.ScrollToHorizontalOffset(Math.Max(0, x * scale - canvasScroll.ViewportWidth / 2));
        canvasScroll.ScrollToVerticalOffset(Math.Max(0, y * scale - canvasScroll.ViewportHeight / 2));
    }

    private void ApplyView()
    {
        canvas.LayoutTransform = new ScaleTransform(scale, scale);
        zoomLabel.Text = $"{scale:P0}";
        canvas.Width = Math.Max(Math.Max(1200, canvasScroll.ViewportWidth / scale),
            nodes.Select(n => n.Position.X + NodeWidth + 160).DefaultIfEmpty(1200).Max());
        canvas.Height = Math.Max(Math.Max(700, canvasScroll.ViewportHeight / scale),
            nodes.Select(n => n.Position.Y + Math.Max(140, n.Element.ActualHeight) + 160).DefaultIfEmpty(700).Max());
        RenderMinimap();
    }

    private void FitView()
    {
        if (nodes.Count == 0) return;
        var minX = nodes.Min(n => n.Position.X);
        var maxX = nodes.Max(n => n.Position.X + NodeWidth);
        var minY = nodes.Min(n => n.Position.Y);
        var maxY = nodes.Max(n => n.Position.Y + 140);
        scale = Math.Clamp(Math.Min(
            (canvasScroll.ViewportWidth - 80) / Math.Max(200, maxX - minX),
            (canvasScroll.ViewportHeight - 80) / Math.Max(200, maxY - minY)), 0.2, 1.6);
        ApplyView();
        canvasScroll.ScrollToHorizontalOffset(Math.Max(0, minX * scale - 40));
        canvasScroll.ScrollToVerticalOffset(Math.Max(0, minY * scale - 40));
    }

    private void AddNode(JsonElement type)
    {
        var nodeType = type.Text("type");
        var id = $"{nodeType.Replace('.', '-')}-{Guid.NewGuid().ToString()[..8]}";
        var position = (X: 320 + nodes.Count * 24, Y: 120 + nodes.Count * 18);
        // 节点目录的展示名字段是 label（node_type_catalog）；display_name 是历史键，
        // 缺失时 Create 拿到空名字，保存必然 422（WorkflowNodeDefinition.name 非空）。
        var displayName = type.Text("label", type.Text("display_name"));
        var node = WorkflowNode.Create(id, nodeType, displayName, position, type);
        nodes.Add(node);
        AttachNodeHandlers(node);
        PushHistory(Snapshot("添加节点"));
        Select(node);
        ScheduleSave();
        RenderCanvas();
    }

    private void Select(WorkflowNode node)
    {
        var additive = Keyboard.Modifiers == ModifierKeys.Control;
        if (!additive) selectedNodes.Clear();
        if (additive && selectedNodes.Contains(node)) selectedNodes.Remove(node);
        else selectedNodes.Add(node);
        selected = selectedNodes.Contains(node) ? node : selectedNodes.LastOrDefault();
        foreach (var other in nodes) other.SetSelected(selectedNodes.Contains(other));
        ClearEdgeSelection();
        RenderInspector();
        if (selected != null && !focusMode) ToggleInspector(true);
        RefreshCanvasButtons();
    }

    // 连线与节点互斥选中（web 端同一时刻只有一个选中对象驱动 deleteKeyCode）
    private void SelectEdge(WorkflowEdge edge)
    {
        if (selected != null)
        {
            selected.SetSelected(false);
            selected = null;
            RenderInspector();
        }
        var key = EdgeKey(edge);
        if (selectedEdgeKey != key)
        {
            if (selectedEdgeKey != null && edgePaths.TryGetValue(selectedEdgeKey, out var previous))
                ApplyEdgeSelection(previous.Curve, false);
            selectedEdgeKey = key;
        }
        if (edgePaths.TryGetValue(key, out var current)) ApplyEdgeSelection(current.Curve, true);
        RefreshDeleteButton();   // 选中了连线：删除按钮必须可用
        FocusCanvas();   // Delete 删除连线要求键盘焦点在画布，而不是上一次点过的输入框
    }

    private void ClearSelection()
    {
        selectedNodes.Clear();
        foreach (var other in nodes) other.SetSelected(false);
        selected = null;
        ClearEdgeSelection();
        RenderInspector();
        RefreshCanvasButtons();
    }

    private void ClearEdgeSelection()
    {
        if (selectedEdgeKey != null)
        {
            if (edgePaths.TryGetValue(selectedEdgeKey, out var path)) ApplyEdgeSelection(path.Curve, false);
            selectedEdgeKey = null;
        }
        RefreshDeleteButton();   // 选中状态变化（含节点选中覆盖连线选中的路径）都刷新按钮
    }

    private static void ApplyEdgeSelection(System.Windows.Shapes.Path curve, bool isSelected)
    {
        curve.Stroke = isSelected ? FlowResource("AccentInk") : FlowResource("Muted");
        curve.StrokeThickness = isSelected ? 3 : 2;
    }

    // 节点入列/恢复后的统一接线：整体拖拽 + 输出端口发起连线 + 锚点实测回调
    private void AttachNodeHandlers(WorkflowNode node)
    {
        node.Element.MouseLeftButtonDown += (s, e) => BeginNodeDrag(s, e, node);
        // P1-1: 布局实测的端口锚点变化（标题换行推挤端口区等）→ 只重画与该
        // 节点相连的边，锚点缓存见 WorkflowNode.MeasureAnchors。
        node.AnchorsChanged = () => RedrawEdgesFor(node);
        foreach (var port in node.Ports)
            if (port.IsOutput)
                port.Element.MouseLeftButtonDown += (s, e) => BeginWireDrag(s, e, port);
            else
                // P3c: 输入端口是连线落点而非拖拽把手——阻断按下冒泡，点击输入
                // 端口不再拖动整个节点（对齐 web Handle 的 mousedown 语义）。
                // 落点解析走 Mouse.DirectlyOver（纯命中测试），不受 Handled 影响。
                port.Element.MouseLeftButtonDown += (_, e) => e.Handled = true;
    }

    private void BeginNodeDrag(object sender, MouseButtonEventArgs e, WorkflowNode node)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        Select(node);
        var element = (FrameworkElement)sender;
        var origin = e.GetPosition(canvas);
        var nodeOrigin = node.Position;
        element.CaptureMouse();
        dragging = true;
        MouseEventHandler moved = (_, me) =>
        {
            // GetPosition(canvas) already inverse-applies the canvas LayoutTransform,
            // so the delta is in unscaled node coordinates — dividing by scale again
            // would make the node trail the cursor at zoom != 1.
            var current = me.GetPosition(canvas);
            var x = Math.Max(0, nodeOrigin.X + (current.X - origin.X));
            var y = Math.Max(0, nodeOrigin.Y + (current.Y - origin.Y));
            node.Position = (x, y);
            Canvas.SetLeft(node.Element, x);
            Canvas.SetTop(node.Element, y);
            RedrawEdgesFor(node);
            // 拖动只改 Position，不重建画布：小地图不同步就会一直显示旧位置。
            RenderMinimap();
        };
        MouseButtonEventHandler up = null!;
        MouseEventHandler lost = null!;
        var committed = false;   // up 与 LostMouseCapture 都会触发时只提交一次
        void Finish()
        {
            dragging = false;
            Mouse.RemoveMouseMoveHandler(element, moved);
            Mouse.RemoveMouseUpHandler(element, up);
            Mouse.RemoveLostMouseCaptureHandler(element, lost);
            if (committed || node.Position == nodeOrigin) return;
            committed = true;
            ApplyView();
            PushHistory(Snapshot("拖动节点"));
            ScheduleSave();
        }
        up = (_, _) =>
        {
            element.ReleaseMouseCapture();
            Finish();
        };
        lost = (_, _) => Finish();
        Mouse.AddMouseMoveHandler(element, moved);
        Mouse.AddMouseUpHandler(element, up);
        Mouse.AddLostMouseCaptureHandler(element, lost);
        e.Handled = true;
    }

    // ============ 连线拖拽（输出端口 → 输入端口） ============
    // 从输出端口按下即捕获鼠标，画一条虚线预览跟随光标；松开时解析落点：
    // 命中输入端口且校验通过则建边，否则（含空白处）静默取消——与 web 的
    // onConnect/isValidConnection 语义一致，非法落点不弹窗、不留半成品。
    private void BeginWireDrag(object sender, MouseButtonEventArgs e, PortSite source)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;   // 端口点击不再冒泡成节点拖拽
        FocusCanvas();      // Escape 取消依赖画布持有键盘焦点
        if (PortAnchor(source.Node, source.Id, true) is not { } anchor)
            return;   // 端口定义已漂移（公式回退也找不到该端口）：不启动连线
        var element = (FrameworkElement)sender;
        element.CaptureMouse();
        pendingWire = new System.Windows.Shapes.Path
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x77, 0x84, 0x7C)),
            StrokeThickness = 2,
            StrokeDashArray = [4, 3],   // 虚线 = 未提交的预览，与实线正式边区分
            IsHitTestVisible = false,   // 预览线绝不能挡住落点端口的命中
        };
        // P3a: 预览虚线插在边层之后、节点层之前（RenderCanvas 先加边对再加节点，
        // children 前段恰好是 2×边数的边层），不再浮在节点上方。
        canvas.Children.Insert(Math.Min(edgePaths.Count * 2, canvas.Children.Count), pendingWire);
        Mouse.OverrideCursor = Cursors.Cross;
        MouseEventHandler moved = (_, me) =>
        {
            // GetPosition(canvas) 与 Canvas.SetLeft 同一坐标系（文件内节点拖拽同款约定）
            if (pendingWire != null) pendingWire.Data = BezierWire(anchor, me.GetPosition(canvas));
        };
        MouseButtonEventHandler up = null!;
        MouseEventHandler lost = null!;
        var finished = false;   // up 释放捕获会再触发 lost，只结算一次
        void Finish(bool commit)
        {
            if (finished) return;
            finished = true;
            Mouse.RemoveMouseMoveHandler(element, moved);
            Mouse.RemoveMouseUpHandler(element, up);
            Mouse.RemoveLostMouseCaptureHandler(element, lost);
            cancelWire = null;
            if (pendingWire != null)
            {
                canvas.Children.Remove(pendingWire);
                pendingWire = null;
            }
            Mouse.OverrideCursor = null;
            element.ReleaseMouseCapture();
            if (commit) TryConnect(source, PortUnderCursor());
        }
        up = (_, _) => Finish(true);
        lost = (_, _) => Finish(false);   // 失去捕获（切窗等）按取消处理
        cancelWire = () => Finish(false);
        Mouse.AddMouseMoveHandler(element, moved);
        Mouse.AddMouseUpHandler(element, up);
        Mouse.AddLostMouseCaptureHandler(element, lost);
    }

    // 解析光标下的输入端口：鼠标捕获不影响 Mouse.DirectlyOver，预览线已关闭
    // 命中测试，所以 DirectlyOver 就是真实的落点元素；沿视觉树上溯找端口行。
    private PortSite? PortUnderCursor()
    {
        for (var visual = Mouse.DirectlyOver as DependencyObject; visual != null; visual = VisualTreeHelper.GetParent(visual))
            if (visual is FrameworkElement { Tag: PortSite port } && !port.IsOutput)
                return port;
        return null;   // 空白画布/节点本体/输出端口 → 取消
    }

    // ============ 连线契约（纯函数，供 TryConnect 与无 UI 回归检查共用） ============
    // 对齐 web workflow-studio 的 validConnection+connect 与后端 catalog._edge：
    // ① 两端 data_type 必须相同；② 禁自连（同节点）；③ 同端口对（四元组）判重
    // ——确定性边 id 下重复连接会造出同 id 两条边，后端直接 422；④ 四元组任一
    // 为空视为无效（对应 web connect 对 sourceHandle/targetHandle 的真值检查）。
    internal static string EdgeId(string sourceNode, string sourcePort, string targetNode, string targetPort) =>
        $"{sourceNode}:{sourcePort}-{targetNode}:{targetPort}";

    internal static bool CanConnect(
        string sourceNode, string sourcePort, string sourceDataType,
        string targetNode, string targetPort, string targetDataType,
        IEnumerable<(string SourceNode, string SourcePort, string TargetNode, string TargetPort)> existingEdges)
    {
        if (sourceNode.Length == 0 || sourcePort.Length == 0 || targetNode.Length == 0 || targetPort.Length == 0) return false;
        if (sourceNode == targetNode) return false;
        if (!string.Equals(sourceDataType, targetDataType, StringComparison.Ordinal)) return false;
        foreach (var edge in existingEdges)
            if (edge.SourceNode == sourceNode && edge.SourcePort == sourcePort
                && edge.TargetNode == targetNode && edge.TargetPort == targetPort)
                return false;
        return true;
    }

    // 建边规则经 CanConnect 纯函数执行（契约细节见上方注释）。
    private bool TryConnect(PortSite source, PortSite? target)
    {
        if (target == null) return false;
        if (!CanConnect(source.Node.Id, source.Id, source.DataType,
                target.Node.Id, target.Id, target.DataType,
                edges.Select(e => (e.Source, e.SourcePort, e.Target, e.TargetPort))))
            return false;
        edges.Add(new WorkflowEdge(source.Node.Id, source.Id, target.Node.Id, target.Id));
        PushHistory(Snapshot("建立连线"));
        ScheduleSave();   // 与节点操作同一条 脏标记 → 防抖 → 版本化 PATCH 保存链路
        RenderCanvas();
        return true;
    }

    // 只删连线本身，两端节点原样保留（web applyEdgeChanges remove 的语义）
    private void DeleteSelectedEdge()
    {
        if (selectedEdgeKey == null) return;
        edges.RemoveAll(e => EdgeKey(e) == selectedEdgeKey);
        selectedEdgeKey = null;
        PushHistory(Snapshot("删除连线"));
        ScheduleSave();
        RenderCanvas();
    }

    // P2-2: 状态栏「删除」统一分派——选中连线删连线，否则选中节点删节点，
    // 与键盘 Delete 的分派顺序一致（连线优先，节点连线互斥选中）。
    private void DeleteSelection()
    {
        if (selectedEdgeKey != null) DeleteSelectedEdge();
        else DeleteSelected();
    }

    // 无任何选中对象时删除按钮禁用（对齐 web 工具栏 disabled 语义）
    private void RefreshDeleteButton()
    {
        if (removeButton != null) removeButton.IsEnabled = selectedEdgeKey != null || selected != null || selectedNodes.Count > 0;
        RefreshCanvasButtons();
    }

    // 拖拽移动时只更新与该节点相连边的 Path Data，避免全量重绘
    private void RedrawEdgesFor(WorkflowNode node)
    {
        foreach (var edge in edges)
        {
            if (edge.Source != node.Id && edge.Target != node.Id) continue;
            if (!edgePaths.TryGetValue(EdgeKey(edge), out var pair)) continue;
            var from = nodes.FirstOrDefault(n => n.Id == edge.Source);
            var to = nodes.FirstOrDefault(n => n.Id == edge.Target);
            if (from == null || to == null) continue;
            var geometry = EdgeGeometry(from, edge.SourcePort, to, edge.TargetPort);
            if (geometry == null) continue;   // 端口 id 漂移（P3b）：保留原样不更新错位几何
            pair.Curve.Data = geometry;
            pair.Hit.Data = geometry;   // 命中层与可视层共用同一份几何
        }
    }

    private static string EdgeKey(WorkflowEdge edge) => EdgeId(edge.Source, edge.SourcePort, edge.Target, edge.TargetPort);

    // 端口圆心即连线端点。P1-1: 优先读布局后实测的锚点缓存（标题换行会把端口
    // 区推下约 19px/行，公式必然脱锚）；缓存缺失（初帧/未布局，如无头检查）回退
    // 固定公式；端口 id 漂移（两边公式都找不到该端口）返回 null，调用方跳过
    // 该边（P3b：宁可少画不可画错）。
    private static Point? PortAnchor(WorkflowNode node, string portId, bool isOutput)
    {
        if (node.AnchorCache != null && node.AnchorCache.TryGetValue(PortSite.Key(portId, isOutput), out var measured))
            return new Point(node.Position.X + measured.X, node.Position.Y + measured.Y);
        var port = node.Ports.FirstOrDefault(p => p.Id == portId && p.IsOutput == isOutput);
        if (port == null) return null;
        return new Point(
            isOutput ? node.Position.X + NodeWidth - 6 : node.Position.X + 6,
            node.Position.Y + PortRowTop + port.Index * PortRowStep);
    }

    private static PathGeometry BezierWire(Point start, Point end) => new([new PathFigure(start,
        [
            new BezierSegment(new Point(start.X + 60, start.Y), new Point(end.X - 60, end.Y), end, true),
        ], false)]);

    private static PathGeometry? EdgeGeometry(WorkflowNode from, string fromPort, WorkflowNode to, string toPort)
    {
        if (PortAnchor(from, fromPort, true) is not { } start) return null;
        if (PortAnchor(to, toPort, false) is not { } end) return null;
        return BezierWire(start, end);
    }

    private void DeleteSelected()
    {
        var targets = selectedNodes.Count > 0 ? selectedNodes.ToList() : selected is { } one ? [one] : [];
        if (targets.Count == 0) return;
        var ids = targets.Select(n => n.Id).ToHashSet();
        edges.RemoveAll(e => ids.Contains(e.Source) || ids.Contains(e.Target));
        selectedEdgeKey = null;
        nodes.RemoveAll(n => ids.Contains(n.Id));
        selectedNodes.Clear();
        selected = null;
        PushHistory(Snapshot("删除节点"));
        ScheduleSave();
        RenderCanvas();
        RenderInspector();
    }

    private void DuplicateSelected()
    {
        var targets = selectedNodes.Count > 0 ? selectedNodes.ToList() : selected is { } one ? [one] : [];
        if (targets.Count == 0) return;
        WorkflowNode? last = null;
        selectedNodes.Clear();
        foreach (var source in targets)
        {
            var clone = WorkflowNode.Create(
                $"{source.Type.Replace('.', '-')}-{Guid.NewGuid().ToString()[..8]}",
                source.Type, source.Name + " 副本", (source.Position.X + 44, source.Position.Y + 44), nodeTypes.FirstOrDefault(t => t.Text("type") == source.Type));
            clone.Config = DeepCopyConfig(source.Config);
            nodes.Add(clone);
            AttachNodeHandlers(clone);
            selectedNodes.Add(clone);
            last = clone;
        }
        PushHistory(Snapshot("复制节点"));
        selected = last;
        foreach (var node in nodes) node.SetSelected(selectedNodes.Contains(node));
        ScheduleSave();
        RenderCanvas();
        RenderInspector();
    }

    // #340/#344: 复制节点时的 config 深拷。字典级浅拷不够：condition 等嵌套可变值
    // （Create/检查器合并写回存 Dictionary<string,object?>，服务端载入形态是
    // JsonElement）仍会共享同一对象，克隆编辑条件同样串写原节点，所以逐层递归。
    // 标量（string/double/bool）不可变，原样保留。
    private static Dictionary<string, object?> DeepCopyConfig(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(source.Count);
        foreach (var (key, value) in source)
            copy[key] = value switch
            {
                Dictionary<string, object?> nested => DeepCopyConfig(nested),
                List<object?> list => list.Select(item => item is Dictionary<string, object?> inner ? DeepCopyConfig(inner) : item).ToList(),
                JsonElement { ValueKind: not JsonValueKind.Undefined } element => element.Clone(),
                _ => value,
            };
        return copy;
    }

    private void AutoLayout()
    {
        var lane = new Dictionary<string, int>();
        var index = 0;
        foreach (var node in nodes)
        {
            var tone = node.Tone;
            lane.TryAdd(tone, 0);
            node.Position = (80 + index * 285, 110 + lane[tone] * 170);
            lane[tone]++;
            index++;
        }
        PushHistory(Snapshot("自动布局"));
        ScheduleSave();
        RenderCanvas();
    }

    // ============ Undo (snapshot-based) ============
    private readonly List<string> history = [];
    private int historyIndex;

    // #344: 快照在 push 时即序列化成字符串（值捕获，不是引用捕获）。这个不变式
    // 依赖 DuplicateSelected 的 config 深拷：若节点间共享可变字典，克隆编辑之后
    // 推入的快照会把被污染的原节点 config 一并冻结，undo/redo 重放时把克隆的
    // 最后编辑写回原节点。
    private string Snapshot(string label) => JsonSerializer.Serialize(new
    {
        label,
        nodes = nodes.Select(n => new Dictionary<string, object?>
        {
            ["id"] = n.Id, ["type"] = n.Type, ["name"] = n.Name,
            ["x"] = n.Position.X, ["y"] = n.Position.Y, ["config"] = n.Config,
        }).ToList(),
        // 与 BuildGraph 相同的 snake_case 结构，保证 Restore 能按 source_node 等字段读回
        edges = edges.Select(e => new Dictionary<string, object?>
        {
            ["id"] = EdgeId(e.Source, e.SourcePort, e.Target, e.TargetPort),
            ["source_node"] = e.Source, ["source_port"] = e.SourcePort,
            ["target_node"] = e.Target, ["target_port"] = e.TargetPort,
        }).ToList(),
    });

    private void Undo()
    {
        if (historyIndex <= 1) return;   // history[0] 是载入基线，到基线即无可撤销
        Restore(history[--historyIndex - 1]);
        ScheduleSave();
    }

    private void Redo()
    {
        if (historyIndex >= history.Count) return;
        Restore(history[historyIndex++]);
        ScheduleSave();
    }

    private void Restore(string snapshotJson)
    {
        try
        {
            using var document = JsonDocument.Parse(snapshotJson);
            var snapshot = document.RootElement;
            nodes.Clear();
            edges.Clear();
            foreach (var row in snapshot.Array("nodes"))
            {
                var type = row.Text("type");
                var definition = nodeTypes.FirstOrDefault(t => t.Text("type") == type);
                if (definition.ValueKind != JsonValueKind.Object) continue;
                // 快照不含端口定义，用节点库类型定义补齐 inputs/outputs
                var node = WorkflowNode.Create(row.Text("id"), type, row.Text("name"), (row.Decimal("x"), row.Decimal("y")), definition);
                if (row.Element("config").ValueKind == JsonValueKind.Object)
                    node.Config = JsonSerializer.Deserialize<Dictionary<string, object?>>(row.Element("config").GetRawText()) ?? [];
                nodes.Add(node);
                AttachNodeHandlers(node);
            }
            foreach (var row in snapshot.Array("edges"))
                edges.Add(new WorkflowEdge(row.Text("source_node"), row.Text("source_port"), row.Text("target_node"), row.Text("target_port")));
            selected = null;
            selectedEdgeKey = null;   // 快照回放后原选中连线多半已不存在，避免悬空引用
            // 重建后的节点全是新对象：残留的旧 selectedNodes 会造成"不可见选中"——
            // 删除键/删除按钮仍按 id 删掉用户看不见选中态的节点，复制则克隆旧配置。
            selectedNodes.Clear();
            RenderCanvas();
            RenderInspector();
        }
        catch (JsonException) { }
    }

    private string SelectedId() => selected?.Id ?? "";

    private void PushHistory(string snapshot)
    {
        if (historyIndex < history.Count) history.RemoveRange(historyIndex, history.Count - historyIndex);
        history.Add(snapshot);
        if (history.Count > 40) history.RemoveAt(0);
        historyIndex = history.Count;
        RefreshCanvasButtons();
    }

    // ============ Autosave (800ms debounce, serialized, version-carried) ============
    private void ScheduleSave()
    {
        generation++;
        UpdateStatus("待保存");
        autosave?.Stop();
        if (dragging) return;
        var timer = new System.Timers.Timer(800) { AutoReset = false };
        // #342: 防抖计时器在切换工作流/导入时不解除，回调执行时再读 workflowId/
        // version/nodes 字段会描述新工作流—— LoadWorkflowAsync 的 GET 空档里
        // workflowId 已是 B 而 nodes 还是 A 的图，回调会把 A 的图 PATCH 进 B。
        // #427 起切换在 flush 前就前移 workflowId，身份检查改以画布归属为准：
        // 调度时捕获 (画布归属, version) 身份，回调发现画布已换主（或版本已随显式
        // 保存推进、焦点已离开）即放弃——切换/导入/导航路径在换画布前都已 flush
        // 本工作流；匹配时把武装目标传进保存链，排队期间再切换由 SaveNowCoreAsync
        // 的画布归属弃权兜底。
        var armedWorkflow = canvasWorkflowId;
        var armedVersion = version;
        timer.Elapsed += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            timer.Stop();   // 回调只停自己的计时器，不碰可能已被替换的 autosave 字段
            if (armedWorkflow != canvasWorkflowId || armedWorkflow != workflowId || armedVersion != version) return;   // 陈旧回调：画布/选择已离开（或编辑已随显式保存落盘）
            await SaveNowAsync(armedWorkflow);
        });
        autosave = timer;
        timer.Start();
    }

    // 保存队列尾。所有调用点都在 UI 线程上，读写无需加锁；导航离开时也要
    // await 它，否则 Deactivate 取消令牌会腰斩在途 PATCH。
    // 返回值 = 本次保存核是否成功落盘（合法弃权——画布已换主/目标不匹配——
    // 也算成功：那份图的待存编辑已由更早的 flush 落盘）。保存失败必须让调用
    // 方看见：校验/发布/切换/导入/离开都会据此中止，避免校验旧草稿、发布旧
    // 草稿或带着未落盘草稿切走（web workflow-studio 的 saveNow() 同款契约）。
    private Task<bool> saveChain = Task.FromResult(true);

    private Task<bool> SaveNowAsync(string? targetWorkflowId = null)
    {
        var previous = saveChain;
        var run = SaveAfterAsync(previous);
        saveChain = run;
        return run;

        async Task<bool> SaveAfterAsync(Task before)
        {
            try { await before; } catch (Exception) { }   // 前一次失败不阻塞本次
            return await SaveNowCoreAsync(targetWorkflowId);
        }
    }

    private async Task<bool> SaveNowCoreAsync(string? targetWorkflowId = null)
    {
        // #427: (归属 id, version, 图) 必须同一时刻快照。本核在保存队列里轮到执行
        // 时，画布可能已经换成别的工作流（或选择已先行切换）——URL 读"当前
        // workflowId"、载荷读当前画布，两者各说各话就会出现 A 的图 PATCH 进
        // workflows/B 的跨界写。PATCH 目标一律取画布归属 canvasWorkflowId；
        // 调用方点名的目标（防抖武装/切换离场 flush）已不等于画布归属时弃权：
        // 那份图的待存编辑已由更早的 flush 落盘，不会丢。
        var graphOwner = canvasWorkflowId;
        if (graphOwner.Length == 0) return true;
        if (targetWorkflowId != null && targetWorkflowId != graphOwner) return true;
        var graphVersion = version;   // PATCH 在途期间也可能切换：响应落地时不把旧工作流的版本号写进新工作流
        var generationAtSave = generation;
        UpdateStatus("保存中");
        try
        {
            var payload = BuildGraph();
            var saved = await Api.SendAsync($"workflows/{graphOwner}", HttpMethod.Patch,
                new { version = graphVersion, draft_graph = payload }, cancellation: lifetime.Token);
            if (lifetime.Token.IsCancellationRequested) return true;
            if (graphOwner != canvasWorkflowId) return true;   // PATCH 在途时画布已换主：版本号/定义归属别的工作流，回写会制造伪 409
            version = saved.Number("version");
            current = saved;
            if (generationAtSave == generation) UpdateStatus($"已保存 · 草稿 V{saved.Number("draft_version")}");
            else return await SaveNowCoreAsync(targetWorkflowId);   // new edits landed while saving（同槽递归，避免自我等待）
            return true;
        }
        catch (OperationCanceledException)
        {
            // 导航/关闭取消在途保存：视图即将离场，吞掉令牌异常防止逃逸到 dispatcher。
            // 取消发生在离开路径上，调用方（离开/切换）不会再推进后续动作。
            UpdateStatus("保存已取消");
            return true;
        }
        catch (Exception error)
        {
            UpdateStatus("保存失败");
            statusLine.Text = $"保存失败：{error.Message.Split('\n')[0]}";
            // 409 = 本地 version 落后（另一端先保存/发布，或导航冲刷与显式保存赛跑）。
            // 静默重拉服务端定义只推进 version/current，不回读图——本地草稿保持
            // 原样，下一次保存自动携带服务器当前版本，而不是停在旧值上无限 409
            // （web workflow-studio 的 invalidateQueries 同款语义）。
            if (error is ApiException { Status: 409 } && graphOwner == canvasWorkflowId)
                await RefreshWorkflowVersionAsync(graphOwner);
            return false;
        }
    }

    /// <summary>409 后只同步版本与定义元数据，绝不覆盖画布上的本地草稿图。</summary>
    private async Task RefreshWorkflowVersionAsync(string targetId)
    {
        try
        {
            var fresh = await Api.SendAsync($"workflows/{targetId}", cancellation: lifetime.Token);
            if (lifetime.Token.IsCancellationRequested || targetId != canvasWorkflowId) return;
            version = fresh.Number("version");
            current = fresh;
            statusLine.Text = "检测到其他端已保存较新版本；已同步版本号，再次保存将覆盖远端草稿";
        }
        catch (Exception)
        {
            // 版本同步是尽力而为：失败时保持旧 version，用户重试保存仍会得到
            // 带原始服务端明细的 409，不会静默变成本地数据丢失。
        }
    }

    private Dictionary<string, object?> BuildGraph() => new()
    {
        ["schema_version"] = 2,
        ["nodes"] = nodes.Select(n => new Dictionary<string, object?>
        {
            ["id"] = n.Id, ["type"] = n.Type, ["name"] = n.Name,
            ["position"] = new Dictionary<string, object> { ["x"] = n.Position.X, ["y"] = n.Position.Y },
            ["inputs"] = n.Inputs, ["outputs"] = n.Outputs, ["config"] = n.Config,
        }).ToList(),
        ["edges"] = edges.Select(e => new Dictionary<string, object?>
        {
            ["id"] = EdgeId(e.Source, e.SourcePort, e.Target, e.TargetPort),
            ["source_node"] = e.Source, ["source_port"] = e.SourcePort,
            ["target_node"] = e.Target, ["target_port"] = e.TargetPort,
        }).ToList(),
    };

    private async Task ValidateAsync()
    {
        // 保存失败不得继续校验：POST validate 校验的是服务端草稿，本地最新编辑
        // 没落盘时结果描述的是旧图（web workflow-studio："草稿保存失败，未校验"）。
        if (!await SaveNowAsync())
        {
            statusLine.Text = "校验已取消：草稿保存未完成";
            return;
        }
        // 动作目标一律取画布归属（与保存核同源）：切换/载入在途窗口里 workflowId
        // 已指向新工作流而画布还是旧图，按 workflowId 发请求会把旧图提交到新工作流。
        if (canvasWorkflowId.Length == 0)
        {
            statusLine.Text = "校验已取消：画布未载入工作流";
            return;
        }
        try
        {
            var report = await Api.SendAsync($"workflows/{canvasWorkflowId}/validate", HttpMethod.Post, cancellation: lifetime.Token);
            var issues = report.Array("issues");
            var errors = issues.Count(i => i.Text("severity") == "ERROR");
            var warnings = issues.Count - errors;
            validationValue.Text = $"{issues.Count} 项";
            statusLine.Text = $"校验完成：{errors} 项错误 · {warnings} 项警告";
            if (issues.Count > 0)
                MessageBox.Show(Host, string.Join("\n", issues.Select(i => $"[{i.Text("severity")}] {i.Text("message")}")), "校验问题");
        }
         catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            MessageBox.Show(Host, error.Message, "校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task PublishAsync()
    {
        // 发布是落不可变版本的动作：保存失败后继续发布会把旧草稿固化为正式版
        // 本（web workflow-studio："草稿保存失败，未发布"）。必须先落盘再发布。
        if (!await SaveNowAsync())
        {
            statusLine.Text = "发布已取消：草稿保存未完成，不会发布旧草稿";
            State.Status = "工作流发布已阻止：草稿保存未完成";
            return;
        }
        // 目标取画布归属（同校验/运行）：切换在途窗口里按 workflowId 发布会把
        // 另一个工作流的旧服务端草稿固化为不可变版本。
        if (canvasWorkflowId.Length == 0)
        {
            statusLine.Text = "发布已取消：画布未载入工作流";
            return;
        }
        try
        {
            await Api.SendAsync($"workflows/{canvasWorkflowId}/publish", HttpMethod.Post, cancellation: lifetime.Token);
            statusLine.Text = "已发布不可变版本";
            State.Status = "工作流版本已发布";
            await LoadVersionsAsync(canvasWorkflowId, workflowLoadVersion);
        }
         catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            MessageBox.Show(Host, error.Message, "发布失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportGraph()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出工作流", Filter = "工作流 JSON|*.json", FileName = $"{current.Text("name", "workflow")}.json",
        };
        if (dialog.ShowDialog(Host) != true) return;
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["schema"] = "mangaflow.workflow.v2",
                ["name"] = current.Text("name"),
                ["description"] = current.Text("description"),
                ["graph"] = BuildGraph(),
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            statusLine.Text = "工作流已导出";
        }
        catch (Exception error)
        {
            MessageBox.Show(Host, error.Message, "导出未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ImportGraphAsync()
    {
        // #342: 导入会换 workflowId，先把当前工作流武装中的防抖编辑落盘（时序同
        // ConfirmLeaveAsync：先取 Enabled 再 Stop——Timer.Stop 会清掉 Enabled，之后
        // 再查就永远查不到武装状态），否则之前打开的工作流的待存编辑被静默丢弃。
        var pendingFlush = autosave is { Enabled: true };
        autosave?.Stop();
        if (pendingFlush)
        {
            // 导入会换 workflowId：当前工作流的待存编辑没落盘就继续导入，
            // 导入成功后旧草稿会被静默覆盖。保存失败时中止导入并重新武装防抖。
            if (!await SaveNowAsync())
            {
                ScheduleSave();
                statusLine.Text = "导入已取消：当前工作流草稿保存未完成，请重试保存后再导入";
                return;
            }
        }
        else await saveChain;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入工作流", Filter = "工作流 JSON|*.json" };
        if (dialog.ShowDialog(Host) != true) return;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(dialog.FileName, lifetime.Token));
            var root = document.RootElement;
            var graph = root.Element("graph");
            if (root.Text("schema") != "mangaflow.workflow.v2" || graph.Number("schema_version") != 2 || graph.Array("nodes").Count == 0)
                throw new InvalidOperationException("导入失败：文件不是 schema_version 2 的工作流图谱（缺少 nodes / edges 或版本不符）。");
            var name = root.Text("name").Length > 0 ? root.Text("name") : System.IO.Path.GetFileNameWithoutExtension(dialog.FileName);
            var imported = await Api.SendAsync($"projects/{ProjectId}/workflows/import", HttpMethod.Post,
                new { name, description = root.Text("description"), graph = JsonSerializer.Deserialize<Dictionary<string, object?>>(graph.GetRawText()) },
                cancellation: lifetime.Token);
            workflowId = imported.Text("id");
            var refreshed = Context!;
            async void Reload() => Activate(refreshed);
            Reload();
        }
         catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            MessageBox.Show(Host, error.Message, "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RunAsync(string[] startNodes, string[] stopNodes)
    {
        if (scopeTarget.SelectedItem is not ComboBoxItem { Tag: string scopeId } || scopeId.Length == 0)
        {
            MessageBox.Show(Host, "请先选择章节或页面运行范围", "运行工作流");
            return;
        }
        try
        {
            var scope = (scopeType.SelectedItem as ComboBoxItem)?.Tag as string ?? "CHAPTER";
            // 目标取画布归属（同发布/校验）：start/stop 节点 id 来自当前画布，
            // 提交给另一个工作流只会得到 422 或错误的运行图。
            if (canvasWorkflowId.Length == 0)
            {
                statusLine.Text = "运行未启动：画布未载入工作流";
                return;
            }
            await Api.SendAsync($"workflows/{canvasWorkflowId}/runs", HttpMethod.Post, new
            {
                scope_type = scope, scope_id = scopeId,
                start_node_ids = startNodes.Where(s => s.Length > 0).ToList(),
                stop_node_ids = stopNodes.Where(s => s.Length > 0).ToList(),
            }, cancellation: lifetime.Token);
            statusLine.Text = "运行已启动";
            await LoadRunsAsync();
        }
         catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            MessageBox.Show(Host, error.Message, "运行未启动", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private JsonElement latestRun;
    private bool runActive;
    // #380：仅剩 PAUSED（审批栅栏）时轮询不再停摆，但重取节流到约 10s 一次；
    // lastPausedFetchTicks 记录上一次 PAUSED 数据落地的 Environment.TickCount64
    // （任何一次取回 PAUSED 列表的请求都会重置窗口），PollTick 据此降频。
    private bool runPaused;
    private long lastPausedFetchTicks;

    // 运行数据端点与刷新时机对齐网页：GET workflows/{id}/runs（后端 created_at
    // 倒序）；启动/取消/重试/审批后立即重取；轮询条件是列表里任一运行处于 RUNNING
    // 或 PAUSED（#380：审批栅栏不该让轮询停摆）——RUNNING 每 tick 重取（网页
    // refetchInterval 3000），仅剩 PAUSED 时降频为约 10s 一次（网页 10000）。
    private async Task LoadRunsAsync()
    {
        // 防重入：上一轮请求未返回时合并为一次后续刷新，避免晚到的旧响应覆盖新结果，
        // 也不丢掉启动/取消/重试后的立即重取。
        if (Interlocked.CompareExchange(ref runsLoading, 1, 0) != 0)
        {
            runsReloadRequested = true;
            return;
        }
        try
        {
            do
            {
            runsReloadRequested = false;
            // 监视面板与动作链（发布/校验/运行）同源，一律取画布归属：切换在途
            // 窗口里 workflowId 已指向新工作流而画布还是旧的，按 workflowId 拉
            // 会让刚启动的运行从监视面板消失。
            var target = canvasWorkflowId;
            if (target.Length == 0) return;   // 画布未载入：没有可展示的运行
            var runs = await Api.SendAsync($"workflows/{target}/runs", cancellation: lifetime.Token);
            if (lifetime.Token.IsCancellationRequested) return;
            if (target != canvasWorkflowId) continue;   // 在途期间画布已换主：丢弃迟到响应
            runRows = runs.EnumerateArray().ToList();
            runMonitor.Children.Clear();
            approvalQueue.Children.Clear();
            runActive = runRows.Any(row => row.Text("status") == "RUNNING");
            // #380：无 RUNNING 但存在 PAUSED（审批栅栏）时也算活跃：别端的审批/
            // 恢复/取消都会推进 run，停摆会把页脚与节点徽标冻结在旧数据上。
            runPaused = !runActive && runRows.Any(row => row.Text("status") == "PAUSED");
            // 任何一次取回 PAUSED 列表的请求都重置 10s 节流窗口（含手动刷新与
            // 动作后的立即重取），PollTick 只在窗口外才降频补拉。
            if (runPaused) lastPausedFetchTicks = Environment.TickCount64;
            if (runRows.Count == 0)
            {
                foreach (var node in nodes) node.SetRunStatus(null);
                runMonitor.Children.Add(new TextBlock
                {
                    Text = "尚未运行已发布版本",
                    Foreground = FlowResource("Muted"), FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                RenderRunHistory();
                continue;
            }
            latestRun = runRows[0];   // 后端倒序，首条即网页 displayedRun 的 runs.data[0] 回退
            var nodeRuns = latestRun.Array("node_runs");
            var done = nodeRuns.Count(n => n.Text("status") == "COMPLETED");
            var summary = new TextBlock
            {
                Text = $"运行 {Labels.Map(Labels.WorkflowRunStatus, latestRun.Text("status"))} · {done}/{nodeRuns.Count}",
                Foreground = FlowResource("Ink"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            };
            runMonitor.Children.Add(summary);
            foreach (var node in nodes)
            {
                var run = nodeRuns.FirstOrDefault(n => n.Text("node_id") == node.Id);
                node.SetRunStatus(run.ValueKind == JsonValueKind.Object
                    ? Labels.Map(Labels.WorkflowRunStatus, run.Text("status")) : null);
            }
            // #365：审批栅栏会把 run 置为 PAUSED（workflow_engine/reconciliation 的
            // 栅栏语义），而 cancel_run 只拒绝终态（lifecycle 排除 COMPLETED/
            // CANCELLED/FAILED）——取消入口必须在 PAUSED 也可用；否则同 scope 的
            // 重复运行守卫 409（planning 把 PAUSED 算活跃）会指示一个 UI 上做不到
            // 的动作。取消仍是唯一的停止途径，不发明别的端点。
            var status = latestRun.Text("status");
            if (status is "RUNNING" or "PAUSED")
            {
                var cancel = FlowAction("取消", async (_, _) =>
                {
                    try
                    {
                        await Api.SendAsync($"workflow-runs/{latestRun.Text("id")}/cancel", HttpMethod.Post, cancellation: lifetime.Token);
                        await LoadRunsAsync();
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception error) { MessageBox.Show(Host, error.Message, "取消失败"); }
                }, "Compact");
                cancel.Margin = new Thickness(12, 0, 0, 0);
                runMonitor.Children.Add(cancel);
            }
            // B04：FAILED 页脚重试对齐网页 retryRun。后端 retry_run 会按失败运行
            // 当时的版本/范围克隆新运行，不会自动触发；按钮在途禁用防双击。
            // PAUSED/RUNNING/CANCELLED 不露出重试（网页同款）。
            if (status == "FAILED")
            {
                var runId = latestRun.Text("id");
                var retry = FlowAction("重试", async (_, _) => await RetryRunAsync(runId), "Compact");
                retry.IsEnabled = !retrying;
                retry.Margin = new Thickness(12, 0, 0, 0);
                runMonitor.Children.Add(retry);
            }
            RenderApprovals(latestRun);
            RenderRunHistory();
            } while (runsReloadRequested && !lifetime.Token.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _ = error;
        }
        finally
        {
            Interlocked.Exchange(ref runsLoading, 0);
        }
    }

    private async Task RetryRunAsync(string runId)
    {
        if (retrying || runId.Length == 0) return;
        retrying = true;
        foreach (var button in runMonitor.Children.OfType<Button>().Where(item => Equals(item.Content, "重试")))
            button.IsEnabled = false;
        try
        {
            await Api.SendAsync($"workflow-runs/{runId}/retry", HttpMethod.Post, cancellation: lifetime.Token);
            statusLine.Text = "已重试运行";
            await LoadRunsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            MessageBox.Show(Host, error.Message, "重试运行失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            retrying = false;
            foreach (var button in runMonitor.Children.OfType<Button>().Where(item => Equals(item.Content, "重试")))
                button.IsEnabled = true;
        }
    }

    // ============ 审批队列（网页 footer 的 WAITING_APPROVAL 行为基准） ============
    // 审批行来自「当前展示运行」的 node_runs（网页 displayedRun.node_runs 过滤
    // WAITING_APPROVAL）。网页对等待节点只有「确认继续」（approve 端点）；
    // 网页与后端都没有节点级「拒绝」动作——拒绝语义由运行级「取消」承担
    // （cancel_run 是唯一的停止途径），桌面保持一致，不发明 reject 端点。
    private void RenderApprovals(JsonElement run)
    {
        foreach (var nodeRun in run.Array("node_runs").Where(item => item.Text("status") == "WAITING_APPROVAL"))
        {
            var isGenerator = nodeRun.Text("node_type") == "generator.page";
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = isGenerator ? "单页生成等待选择模型" : "采用候选后继续",
                FontWeight = FontWeights.Bold, FontSize = 12,
                Foreground = FlowResource("Ink"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
            });
            Button approve = null!;
            if (isGenerator)
            {
                // 图片模型列表 = 网页 imageModels（IMAGE+image_edit 再过 creatorVisibleModels）
                var modelBox = new ComboBox { Width = 220, MaxDropDownHeight = 320 };
                System.Windows.Automation.AutomationProperties.SetName(modelBox, "选择图片模型");
                modelBox.Items.Add(new ComboBoxItem { Tag = "", Content = "选择图片模型" });
                foreach (var model in imageModels.Where(m =>
                             (m.Flag("enabled") && m.Flag("display_enabled")) || m.Text("logical_alias") == drawModel))
                    modelBox.Items.Add(new ComboBoxItem
                    {
                        Tag = model.Text("logical_alias"),
                        Content = $"{model.Text("provider")} · {model.Text("display_name")}",
                    });
                modelBox.SelectedItem = modelBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == drawModel)
                    ?? modelBox.Items.OfType<ComboBoxItem>().First();
                modelBox.SelectionChanged += (_, _) =>
                {
                    if (modelBox.SelectedItem is ComboBoxItem { Tag: string value })
                    {
                        drawModel = value;
                        // 网页：generator.page 未选模型前「确认继续」禁用；#391 起与 web
                        // 谓词同构——选中别名还必须仍是 imageModels 目录成员（web 的
                        // imageModels.some 口径；桌面按全目录 Any 判定：豁免行
                        // alias==drawModel 时 Any 必真，与含豁免行的可见集等价）。
                        approve.IsEnabled = !approving && drawModel.Length > 0
                            && imageModels.Any(m => m.Text("logical_alias") == drawModel);
                    }
                };
                var resolutionBox = new ComboBox { Width = 76, Margin = new Thickness(8, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(resolutionBox, "选择图片清晰度");
                foreach (var option in new[] { "1K", "2K", "4K" }) resolutionBox.Items.Add(option);
                resolutionBox.SelectedItem = drawResolution;
                resolutionBox.SelectionChanged += (_, _) =>
                {
                    if (resolutionBox.SelectedItem is string value) drawResolution = value;
                };
                row.Children.Add(modelBox);
                row.Children.Add(resolutionBox);
            }
            else
            {
                // 网页此处是跳转单页生成页采用候选的链接
                var adopt = FlowAction("前往采用", async (_, _) => await Context!.NavigateSection("generate", ""), "Compact");
                adopt.Margin = new Thickness(0, 0, 8, 0);
                row.Children.Add(adopt);
            }
            approve = FlowAction("确认继续", async (_, _) => await ApproveNodeAsync(nodeRun), "CompactInk");
            approve.Margin = new Thickness(8, 0, 0, 0);
            // #391：别名失效后重渲染，下拉回退占位项的赋值发生在 SelectionChanged
            // 挂接之前，事件不触发、drawModel 保留失效别名——初始使能必须用与上面
            // 及 web 相同的目录成员资格谓词，拦下 image_model_alias 已不在目录的提交。
            approve.IsEnabled = !approving
                && (!isGenerator || (drawModel.Length > 0 && imageModels.Any(m => m.Text("logical_alias") == drawModel)));
            row.Children.Add(approve);
            approvalQueue.Children.Add(row);
        }
    }

    // 审批动作对齐网页 approveWorkflowNode：GENERATE 栅栏必须携带显式图片模型与
    // 清晰度，APPROVE 栅栏载荷为空对象；成功后重取 runs（网页 runs.refetch）。
    private async Task ApproveNodeAsync(JsonElement nodeRun)
    {
        if (approving) return;
        approving = true;
        try
        {
            var isGenerator = nodeRun.Text("node_type") == "generator.page";
            var payload = isGenerator
                ? new { image_model_alias = drawModel.Length > 0 ? drawModel : null, resolution = drawResolution }
                : (object)new { };
            await Api.SendAsync(
                $"workflow-runs/{nodeRun.Text("workflow_run_id")}/nodes/{nodeRun.Text("node_id")}/approve",
                HttpMethod.Post, payload, cancellation: lifetime.Token);
            statusLine.Text = "已确认继续";
            await LoadRunsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            statusLine.Text = $"审批失败：{error.Message.Split('\n')[0]}";
        }
        finally
        {
            approving = false;
        }
    }

    // ============ 运行历史（桌面补充的只读列表） ============
    // 网页只把 runs 列表用于页脚当前运行态与审批行；桌面把同一份数据补一个
    // 历史列表：状态 / 范围 / 节点进度 / 时间。记录无「触发者」字段（后端
    // WorkflowRunRead 不含操作人），以运行范围代替。
    private void RenderRunHistory()
    {
        runHistory.Children.Clear();
        if (runRows.Count == 0)
        {
            runHistory.Children.Add(new TextBlock
            {
                Text = "尚未运行已发布版本",
                Foreground = FlowResource("Muted"), FontSize = 12,
            });
            return;
        }
        foreach (var run in runRows.Take(8))
        {
            var nodeRuns = run.Array("node_runs");
            var done = nodeRuns.Count(item => item.Text("status") == "COMPLETED");
            var time = DateTimeOffset.TryParse(run.Text("created_at"), out var date)
                ? date.ToLocalTime().ToString("MM-dd HH:mm") : "";
            runHistory.Children.Add(new TextBlock
            {
                Text = $"{Labels.Map(Labels.WorkflowRunStatus, run.Text("status"))} · {ScopeLabel(run)} · {done}/{nodeRuns.Count} · {time}",
                Foreground = FlowResource("Ink"),
                FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    private string ScopeLabel(JsonElement run)
    {
        var id = run.Text("scope_id");
        return run.Text("scope_type") switch
        {
            "CHAPTER" => chapters.FirstOrDefault(c => c.Id == id) is { } chapter ? $"第 {chapter.Ordinal} 章" : "章节范围",
            "PAGE" => scopePages.FirstOrDefault(p => p.Id == id) is { } page ? $"第 {page.PageNumber} 页" : "页面范围",
            "CANDIDATE" => "候选范围",
            "PROJECT" => "项目范围",
            var type => type,
        };
    }

    private void UpdateStatus(string label)
    {
        draftValue.Text = current.ValueKind == JsonValueKind.Object ? $"V{current.Number("draft_version")}" : "—";
        UpdatePublishedMetric();
        saveValue.Text = label.Split('·')[0].Trim();
        if (createFailed.Length == 0) statusLine.Text = "";
    }

    private void UpdatePublishedMetric()
    {
        publishedValue.Text = versionsFailed ? "读取失败"
            : publishedVersions.Count > 0 ? $"V{publishedVersions[0].Number("revision")}"
            : current.ValueKind == JsonValueKind.Object && current.Text("published_version_id").Length > 0 ? "版本就绪"
            : "尚未发布";
    }

    // ============ 节点检查器（配置项/出现条件/值域对齐网页 workflow-studio） ============
    // 每项的出现条件、默认值与写回键名逐项对齐网页：
    // - 建议清晰度：仅 generator.page（默认 1K，写回 resolution）；
    // - 文本模型+温度：仅 config.model_alias 为真值时（agent./quality./director.
    //   新节点默认 "auto"），模型下拉来源 = 网页 selectedTextModels 过滤逻辑；
    // - 超时/重试/提示词/备注：所有节点；condition 三件套：仅 control.condition。
    // 并发/锁定/需要审批三项网页检查器未渲染（仅存在于 config 契约），桌面按后端
    // schema 的值域补上编辑入口，见文末差异说明。
    private void RenderInspector()
    {
        inspector.Children.Clear();
        if (selected == null)
        {
            inspectorHeading.Text = "属性面板";
            inspector.Children.Add(new TextBlock
            {
                Text = "从这里开始", Foreground = FlowResource("Ink"),
                FontWeight = FontWeights.Bold, FontSize = 15,
            });
            foreach (var step in new[]
                     {
                         "选择节点查看配置", "拖动端口建立连线", "校验草稿并修复问题", "发布不可变版本", "选择范围后运行",
                     })
                inspector.Children.Add(new TextBlock
                {
                    Text = step, Foreground = FlowResource("Muted"),
                    FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
                });
            return;
        }
        var node = selected;
        var config = node.ConfigElement;
        inspectorHeading.Text = node.Name;

        var name = new TextBox { Text = node.Name };
        System.Windows.Automation.AutomationProperties.SetName(name, "节点名称");
        // SetName 同步画布标题；标题换行变化会推挤端口区并触发锚点重测+边重画
        name.TextChanged += (_, _) => { node.SetName(name.Text); ScheduleSave(); };

        inspector.Children.Add(DarkLabel("节点名称"));
        inspector.Children.Add(name);
        inspector.Children.Add(DarkLabel("节点类型"));
        inspector.Children.Add(new TextBlock { Text = node.Type, Foreground = FlowResource("Muted"), FontFamily = (FontFamily)Application.Current.FindResource("Mono"), FontSize = 12 });

        // generator.page：图片模型在审批时必须显式选择（网页检查器为只读说明 + 建议清晰度）
        if (node.Type == "generator.page")
        {
            inspector.Children.Add(DarkLabel("模型"));
            var modelNote = new TextBox { Text = "必须显式选择供应商图片模型", IsReadOnly = true };
            System.Windows.Automation.AutomationProperties.SetName(modelNote, "模型说明");
            inspector.Children.Add(modelNote);
            var resolution = new ComboBox {  };
            System.Windows.Automation.AutomationProperties.SetName(resolution, "建议清晰度");
            foreach (var option in new[] { "1K", "2K", "4K" }) resolution.Items.Add(option);
            resolution.SelectedItem = config.Text("resolution", "1K") is "1K" or "2K" or "4K" ? config.Text("resolution", "1K") : "1K";
            resolution.SelectionChanged += (_, _) =>
            {
                if (resolution.SelectedItem is string value) { node.SetConfig("resolution", value); ScheduleSave(); }
            };
            inspector.Children.Add(DarkLabel("建议清晰度"));
            inspector.Children.Add(resolution);
        }

        // 文本模型+温度：网页在 config.model_alias 为真值时才渲染（新 agent./quality./
        // director. 节点默认 "auto"，source/generator 节点为 null → 不出现）。
        var alias = config.Text("model_alias");
        if (alias.Length > 0)
        {
            var aliasBox = new ComboBox();
            System.Windows.Automation.AutomationProperties.SetName(aliasBox, "文本模型");
            // 网页 workflow-studio 的下拉只有 selectedTextModels，"auto" 值无对应选项
            // 会渲染成空白；桌面固定提供 auto 选项（文案对齐网页设置页「自动路由」），
            // 保证默认值可见且可改回。
            aliasBox.Items.Add(new ComboBoxItem { Tag = "auto", Content = "自动路由" });
            foreach (var model in VisibleTextModels(node, alias))
                aliasBox.Items.Add(new ComboBoxItem
                {
                    Tag = model.Text("logical_alias"),
                    Content = $"{model.Text("provider")} · {model.Text("display_name")}",
                });
            aliasBox.SelectedItem = aliasBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == alias);
            aliasBox.SelectionChanged += (_, _) =>
            {
                if (aliasBox.SelectedItem is ComboBoxItem { Tag: string value }) { node.SetConfig("model_alias", value); ScheduleSave(); }
            };
            inspector.Children.Add(DarkLabel("文本模型"));
            inspector.Children.Add(aliasBox);

            var temperature = new TextBox
            {
                Text = config.Decimal("temperature", 0.2).ToString("0.###", CultureInfo.InvariantCulture),
            };
            System.Windows.Automation.AutomationProperties.SetName(temperature, "温度");
            AttachNumberEditor(temperature, node, "temperature", 0, 2, 0.2, round: false);
            inspector.Children.Add(DarkLabel("温度（0-2）"));
            inspector.Children.Add(temperature);
        }

        var timeout = new TextBox { Text = ((int)config.Decimal("timeout_seconds", 900)).ToString() };
        System.Windows.Automation.AutomationProperties.SetName(timeout, "超时（秒）");
        AttachNumberEditor(timeout, node, "timeout_seconds", 30, 3600, 900, round: true);
        var retries = new TextBox { Text = ((int)config.Decimal("max_attempts", 3)).ToString() };
        System.Windows.Automation.AutomationProperties.SetName(retries, "重试次数");
        AttachNumberEditor(retries, node, "max_attempts", 1, 10, 3, round: true);
        inspector.Children.Add(DarkLabel("超时（秒）"));
        inspector.Children.Add(timeout);
        inspector.Children.Add(DarkLabel("重试次数"));
        inspector.Children.Add(retries);

        // 桌面补充（网页检查器未渲染）：并发值域来自后端 schema（1-8，默认 1）
        var concurrency = new TextBox { Text = ((int)config.Decimal("concurrency", 1)).ToString() };
        System.Windows.Automation.AutomationProperties.SetName(concurrency, "并发");
        AttachNumberEditor(concurrency, node, "concurrency", 1, 8, 1, round: true);
        inspector.Children.Add(DarkLabel("并发（1-8）"));
        inspector.Children.Add(concurrency);

        var prompt = new TextBox
        {
            AcceptsReturn = true, MinHeight = 70,
            Text = config.Text("prompt_template"),
        };
        System.Windows.Automation.AutomationProperties.SetName(prompt, "提示词");
        prompt.TextChanged += (_, _) => { node.SetConfig("prompt_template", prompt.Text.Length == 0 ? null : prompt.Text); ScheduleSave(); };

        inspector.Children.Add(DarkLabel("提示词"));
        inspector.Children.Add(prompt);

        // condition 三件套：仅 control.condition（默认 path="$"、operator="exists"）
        if (node.Type == "control.condition")
        {
            var path = new TextBox { Text = ConditionText(node, "path", "$") };
            System.Windows.Automation.AutomationProperties.SetName(path, "JSON 路径");
            path.TextChanged += (_, _) => { SetConditionValue(node, "path", path.Text); ScheduleSave(); };
            var operators = new ComboBox {  };
            System.Windows.Automation.AutomationProperties.SetName(operators, "比较符");
            foreach (var (value, label) in new[]
                     {
                         ("exists", "存在"), ("eq", "等于"), ("ne", "不等于"), ("contains", "包含"),
                         ("gt", "大于"), ("gte", "大于等于"), ("lt", "小于"), ("lte", "小于等于"),
                     })
                operators.Items.Add(new ComboBoxItem { Tag = value, Content = label });
            var currentOperator = ConditionText(node, "operator", "exists");
            operators.SelectedItem = operators.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => (string?)item.Tag == currentOperator)
                ?? operators.Items.OfType<ComboBoxItem>().First(item => (string?)item.Tag == "exists");
            var conditionValue = new TextBox { Text = ConditionText(node, "value", "") };
            System.Windows.Automation.AutomationProperties.SetName(conditionValue, "比较值");
            operators.SelectionChanged += (_, _) =>
            {
                if (operators.SelectedItem is ComboBoxItem { Tag: string value })
                {
                    SetConditionValue(node, "operator", value);
                    SetConditionValue(node, "value", ParseConditionValue(conditionValue.Text, value));
                    ScheduleSave();
                }
            };
            conditionValue.TextChanged += (_, _) =>
            {
                var op = (operators.SelectedItem as ComboBoxItem)?.Tag as string ?? "exists";
                SetConditionValue(node, "value", ParseConditionValue(conditionValue.Text, op));
                ScheduleSave();
            };
            inspector.Children.Add(DarkLabel("JSON 路径"));
            inspector.Children.Add(path);
            inspector.Children.Add(DarkLabel("比较符"));
            inspector.Children.Add(operators);
            inspector.Children.Add(DarkLabel("比较值"));
            inspector.Children.Add(conditionValue);
        }

        var notes = new TextBox
        {
            AcceptsReturn = true, MinHeight = 44,
            Text = config.Text("notes"),
        };
        System.Windows.Automation.AutomationProperties.SetName(notes, "备注");
        notes.TextChanged += (_, _) => { node.SetConfig("notes", notes.Text.Length == 0 ? null : notes.Text); ScheduleSave(); };
        inspector.Children.Add(DarkLabel("备注"));
        inspector.Children.Add(notes);

        // 桌面补充（网页检查器未渲染，config 契约支持）：锁定 / 需要审批
        var locked = new CheckBox
        {
            Content = "锁定", IsChecked = config.Flag("locked"), Margin = new Thickness(0, 12, 0, 0),
            Foreground = FlowResource("Ink"),
        };
        System.Windows.Automation.AutomationProperties.SetName(locked, "锁定");
        locked.Checked += (_, _) => { node.SetConfig("locked", true); ScheduleSave(); };
        locked.Unchecked += (_, _) => { node.SetConfig("locked", false); ScheduleSave(); };
        var requiresApproval = new CheckBox
        {
            Content = "需要审批", IsChecked = config.Flag("requires_approval"), Margin = new Thickness(0, 6, 0, 0),
            Foreground = FlowResource("Ink"),
        };
        System.Windows.Automation.AutomationProperties.SetName(requiresApproval, "需要审批");
        requiresApproval.Checked += (_, _) => { node.SetConfig("requires_approval", true); ScheduleSave(); };
        requiresApproval.Unchecked += (_, _) => { node.SetConfig("requires_approval", false); ScheduleSave(); };
        inspector.Children.Add(locked);
        inspector.Children.Add(requiresApproval);
    }

    // 网页数值输入框的等价行为：可解析的输入立即写回钳制值（网页 onChange 里
    // Number.isFinite 检查后 Math.min/max 钳制写回），半输入（"1e"）保持旧值。
    // 网页 input 是受控组件、写回会同步重渲显示；桌面在失焦时才把显示对齐到已
    // 写回的钳制值，避免输入过程中重置光标。
    private void AttachNumberEditor(TextBox box, WorkflowNode node, string key, double min, double max, double fallback, bool round)
    {
        box.TextChanged += (_, _) =>
        {
            var text = box.Text.Trim();
            if (text.Length == 0 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return;
            var value = Math.Clamp(round ? Math.Round(parsed) : parsed, min, max);
            node.SetConfig(key, round ? (int)value : value);
            ScheduleSave();
        };
        box.LostFocus += (_, _) =>
        {
            var value = node.ConfigElement.Decimal(key, fallback);
            box.Text = round
                ? ((int)value).ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.###", CultureInfo.InvariantCulture);
        };
    }

    // condition 子键读取（网页 String(condition.path ?? "$") 等默认值语义）
    private static string ConditionText(WorkflowNode node, string key, string fallback)
    {
        var condition = node.ConfigElement.Element("condition");
        return condition.ValueKind == JsonValueKind.Object ? condition.Text(key, fallback) : fallback;
    }

    // Align with web parseConditionValue: comparison operators submit JSON
    // literals so $.ready eq true is not the string "true" (#798).
    internal static object? ParseConditionValue(string raw, string op)
    {
        if (op is "exists") return raw;
        var trimmed = raw.Trim();
        if (trimmed == "true") return true;
        if (trimmed == "false") return false;
        if (trimmed == "null") return null;
        if (trimmed.Length > 0
            && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric)
            && !double.IsNaN(numeric) && !double.IsInfinity(numeric))
        {
            var rounded = Math.Round(numeric);
            if (Math.Abs(numeric - rounded) < double.Epsilon && rounded is >= int.MinValue and <= int.MaxValue)
                return (int)rounded;
            return numeric;
        }
        return raw;
    }

    // condition 写回走「合并已有键再覆盖单键」（网页 { ...condition, path } 展开
    // 语义），不丢弃 path/operator/value 之外的键。
    private static void SetConditionValue(WorkflowNode node, string key, object? value)
    {
        var merged = new Dictionary<string, object?>();
        if (node.Config.TryGetValue("condition", out var raw))
        {
            if (raw is JsonElement { ValueKind: JsonValueKind.Object } element)
                foreach (var property in element.EnumerateObject()) merged[property.Name] = property.Value.Clone();
            else if (raw is Dictionary<string, object?> dictionary)
                foreach (var entry in dictionary) merged[entry.Key] = entry.Value;
        }
        merged[key] = value;
        node.SetConfig("condition", merged);
    }

    private static TextBlock DarkLabel(string text) => new()
    {
        Text = text, FontSize = 12, FontWeight = FontWeights.Bold,
        Foreground = FlowResource("Muted"), Margin = new Thickness(0, 12, 0, 4),
    };

    public override void PollTick()
    {
        // #380：RUNNING 每 tick 重取；仅剩 PAUSED 时节流到约 10s 一次（网页
        // refetchInterval 3000/10000 的桌面同构契约）；全部终态不轮询。
        if (runActive) _ = LoadRunsAsync();
        else if (runPaused && Environment.TickCount64 - lastPausedFetchTicks >= 10_000) _ = LoadRunsAsync();
    }

    public override Task RefreshAsync()
    {
        _ = LoadRunsAsync();
        return Task.CompletedTask;
    }

    // 测试缝：headless 检查无法驱动保存失败后的放弃/留下确认（ProjectSettingsView
    // 的 LeaveConfirmOverride 同款目的）。null 时走 MessageBox。
    internal Func<string, Task<bool>>? SaveFailLeaveOverride;
    internal Func<string, Task<bool>>? RestoreConfirmOverride;

    public override async Task<bool> ConfirmLeaveAsync()
    {
        // Flush the debounced draft AND await any PATCH already in flight: returning
        // first would let Deactivate() cancel the lifetime token mid-request.
        // Capture the armed state BEFORE Stop() — Timer.Stop() clears Enabled,
        // so checking it afterwards never flushed the pending 800ms debounce and
        // the last edits were silently lost on navigation.
        var pendingFlush = autosave is { Enabled: true };
        autosave?.Stop();
        var saved = pendingFlush ? await SaveNowAsync() : await saveChain;
        if (saved) return true;
        // A01：保存失败后默认禁止离开（发布旧草稿/丢草稿的风险都在离场动作里）。
        // 提供显式弃稿出口：用户明确选择放弃才放行，且选择留在本页时草稿原样
        // 保留在画布上，重新武装防抖等待下一次保存。
        var discard = SaveFailLeaveOverride is { } prompt
            ? await prompt("当前工作流草稿保存失败。留在本页保留草稿稍后重试，或放弃未保存修改离开。")
            : new ConfirmDialog(Host, "离开确认", "当前工作流草稿保存失败。确定放弃未保存的修改并离开吗？\n（选择“取消”可留在本页，草稿保留在画布上等待重试）", "放弃并离开", danger: true).ShowDialog() == true;
        if (!discard)
        {
            ScheduleSave();
            return false;
        }
        return true;
    }

    /// <summary>
    /// #428: 重连（重新连接 → ConnectAsync → OpenProjectAsync 同项目分支）在
    /// 离开确认被拒绝时的保真激活。保真入口只重绑新 ApiClient 并做一次无提示
    /// 的防抖冲刷尝试：外层确认刚跑过、留守决定已做，这里再弹一次「保存失败/
    /// 放弃」既重复，答案还被丢弃（旧实现 await ConfirmLeaveAsync() 不取结果，
    /// 选「放弃」后画布仍留着已弃的草稿且防抖未武装）。冲刷失败不弹窗，交回
    /// 防抖重试（画布节点/边原地保留，不整链重载）。
    /// </summary>
    internal async void ActivatePreservingDrafts(WorkspaceContext context)
    {
        base.Activate(context);
        var pendingFlush = autosave is { Enabled: true };
        autosave?.Stop();
        if (pendingFlush && !await SaveNowAsync()) ScheduleSave();
    }

    // ============ Node visual model ============
    private sealed class WorkflowNode
    {
        public required string Id { get; init; }
        public required string Type { get; init; }
        public string Name;
        public (double X, double Y) Position;
        public JsonElement Inputs { get; init; }
        public JsonElement Outputs { get; init; }
        public Dictionary<string, object?> Config { get; set; } = [];
        public required Border Element { get; init; }
        private TextBlock? statusBadge;
        private TextBlock? titleBlock;
        // 端口站点表：连线拖拽的发起端与命中端都从这里取（Tag 挂在端口行 Border 上）
        public readonly List<PortSite> Ports = [];
        // P1-1: 实测锚点缓存——键 PortSite.Key(端口)，值为端口圆点圆心相对节点根
        // 元素左上角的偏移；布局完成前为 null（PortAnchor 回退固定公式）。
        public Dictionary<string, Point>? AnchorCache;
        // 实测锚点与旧值有实际变化（标题换行推挤端口区等）时由 MeasureAnchors
        // 触发；视图接线成 RedrawEdgesFor（见 AttachNodeHandlers）。
        public Action? AnchorsChanged;

        public JsonElement ConfigElement
        {
            get
            {
                var json = JsonSerializer.Serialize(Config);
                return JsonDocument.Parse(json).RootElement.Clone();
            }
        }

        public string Tone => Type.StartsWith("source.") ? "input"
            : Type.StartsWith("control.") ? "control"
            : Type.StartsWith("generator.") || Type.StartsWith("output.") ? "output"
            : Type.StartsWith("quality.") ? "quality"
            : "agent";

        private static Color ToneColor(string tone) => tone switch
        {
            "input" => Color.FromRgb(0x39, 0x7B, 0x68),
            "agent" => Color.FromRgb(0x32, 0x6B, 0x91),
            "control" => Color.FromRgb(0xB7, 0x7C, 0x26),
            "output" => Color.FromRgb(0xB9, 0x47, 0x35),
            _ => Color.FromRgb(0x78, 0x62, 0xA4),
        };

        public static WorkflowNode Create(string id, string type, string name, (double X, double Y) position, JsonElement typeDefinition)
        {
            var node = new WorkflowNode
            {
                Id = id,
                Type = type,
                Name = name,
                Position = position,
                Inputs = typeDefinition.Element("inputs"),
                Outputs = typeDefinition.Element("outputs"),
                Element = new Border { Width = NodeWidth },
            };
            node.Config = new Dictionary<string, object?>
            {
                ["model_alias"] = type.StartsWith("agent.") || type.StartsWith("quality.") || type.StartsWith("director.") ? "auto" : null,
                ["prompt_template"] = "",
                ["system_instruction"] = "",
                ["temperature"] = 0.2,
                ["timeout_seconds"] = 900,
                ["max_attempts"] = 3,
                ["concurrency"] = 1,
                ["resolution"] = type == "generator.page" ? "1K" : null,
                ["locked"] = false,
                ["notes"] = "",
                ["condition"] = new Dictionary<string, object?>(),
                ["requires_approval"] = type is "generator.page" or "control.approval",
            };
            node.BuildVisual();
            return node;
        }

        public static WorkflowNode From(JsonElement row)
        {
            var position = row.Element("position");
            var node = new WorkflowNode
            {
                Id = row.Text("id"),
                Type = row.Text("type"),
                Name = row.Text("name"),
                Position = (position.Decimal("x"), position.Decimal("y")),
                Inputs = row.Element("inputs"),
                Outputs = row.Element("outputs"),
                Element = new Border { Width = NodeWidth },
            };
            node.Config = row.Element("config").ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(row.Element("config").GetRawText()) ?? []
                : [];
            node.BuildVisual();
            return node;
        }

        public void SetConfig(string key, object? value) => Config[key] = value;

        // 重命名同步画布标题；换行数变化会推挤端口区 → SizeChanged → 重测锚点 → 重画边
        public void SetName(string name)
        {
            Name = name;
            if (titleBlock == null || titleBlock.Text == name) return;
            titleBlock.Text = name;
        }

        // 推迟到布局稳定后测量：Loaded/SizeChanged 触发时同轮布局可能尚未完成，
        // 立即 TranslatePoint 会读到半途位置。
        private void QueueAnchorMeasure() =>
            Element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(MeasureAnchors));

        // P1-1: 实测各端口圆点圆心（相对节点根元素）。web 端 React Flow 从 Handle
        // 的 DOM 实测位置画边，这里等价：端口圆点无论被标题换行推到哪里，锚点
        // 跟着圆点走。未完成布局的端口直接放弃本次测量，等下一个信号重测。
        public void MeasureAnchors()
        {
            if (Ports.Count == 0 || !Element.IsArrangeValid) return;
            var measured = new Dictionary<string, Point>();
            foreach (var port in Ports)
            {
                if (port.Dot is not { } dot || !dot.IsArrangeValid) return;
                measured[PortSite.Key(port.Id, port.IsOutput)] = dot.TranslatePoint(new Point(dot.Width / 2, dot.Height / 2), Element);
            }
            if (AnchorCache != null && AnchorCache.Count == measured.Count)
            {
                var unchanged = true;
                foreach (var entry in measured)
                    if (!AnchorCache.TryGetValue(entry.Key, out var prior)
                        || Math.Abs(prior.X - entry.Value.X) > 0.5 || Math.Abs(prior.Y - entry.Value.Y) > 0.5)
                    { unchanged = false; break; }
                if (unchanged) return;   // 亚像素抖动不触发重绘
            }
            AnchorCache = measured;
            AnchorsChanged?.Invoke();
        }

        private void BuildVisual()
        {
            var tone = Tone;
            var color = ToneColor(tone);
            var header = new Border
            {
                Background = FlowResource("Paper"),
                BorderBrush = FlowResource("Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(9, 4, 9, 4),
                Child = new DockPanel(),
            };
            statusBadge = new TextBlock
            {
                Text = "DRAFT", FontSize = 12, Foreground = FlowResource("Muted"),
                FontFamily = (FontFamily)Application.Current.FindResource("Mono"),
            };
            var headerDock = (DockPanel)header.Child;
            DockPanel.SetDock(statusBadge, Dock.Right);
            headerDock.Children.Add(statusBadge);
            headerDock.Children.Add(new TextBlock
            {
                Text = Type, FontSize = 12, Foreground = FlowResource("Muted"),
                FontFamily = (FontFamily)Application.Current.FindResource("Mono"),
            });
            var title = new TextBlock
            {
                Text = Name, FontSize = 16, FontWeight = FontWeights.Bold,
                Foreground = FlowResource("Ink"),
                FontFamily = (FontFamily)Application.Current.FindResource("Serif"),
                Margin = new Thickness(9, 8, 9, 8), TextWrapping = TextWrapping.Wrap,
            };
            titleBlock = title;
            // P1-1: 标题换行改变端口区起点——尺寸一变就排队重测端口锚点
            title.SizeChanged += (_, _) => QueueAnchorMeasure();
            var ports = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 40 };
            ports.ColumnDefinitions.Add(new ColumnDefinition());
            ports.ColumnDefinitions.Add(new ColumnDefinition());
            var inputs = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
            if (Inputs.ValueKind == JsonValueKind.Array)
                foreach (var input in Inputs.EnumerateArray())
                {
                    var port = new PortSite
                    {
                        Node = this, Id = input.Text("id"), DataType = input.Text("data_type"),
                        IsOutput = false, Index = inputs.Children.Count,
                    };
                    Ports.Add(port);
                    inputs.Children.Add(BuildPortRow(port, input.Text("label")));
                }
            var outputs = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
            if (Outputs.ValueKind == JsonValueKind.Array)
                foreach (var output in Outputs.EnumerateArray())
                {
                    var port = new PortSite
                    {
                        Node = this, Id = output.Text("id"), DataType = output.Text("data_type"),
                        IsOutput = true, Index = outputs.Children.Count,
                    };
                    Ports.Add(port);
                    outputs.Children.Add(BuildPortRow(port, output.Text("label")));
                }
            Grid.SetColumn(inputs, 0);
            Grid.SetColumn(outputs, 1);
            ports.Children.Add(inputs);
            ports.Children.Add(outputs);
            var content = new StackPanel();
            content.Children.Add(header);
            content.Children.Add(title);
            content.Children.Add(ports);
            Element.Background = FlowResource("Surface");
            Element.BorderBrush = FlowResource("LineDark");
            Element.BorderThickness = new Thickness(1);
            Element.Child = content;
            var topBar = new Border
            {
                Height = 3, Background = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
            };
            content.Children.Insert(0, topBar);
            Element.Loaded += (_, _) => QueueAnchorMeasure();
        }

        public void SetSelected(bool isSelected)
        {
            Element.BorderBrush = isSelected
                ? FlowResource("AccentInk")
                : FlowResource("LineDark");
            Element.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
        }

        public void SetRunStatus(string? status)
        {
            if (statusBadge != null) statusBadge.Text = status ?? "DRAFT";
        }

        // 端口行 = 整行命中区（Tag 携带 PortSite 供落点解析）+ data_type 圆点 + 标签。
        // 圆点配色与 web 端 .handle.text/.json/.image/... 一致；负边距让圆点探出
        // 节点边缘，圆心正好落在连线锚点上（web 的 Handle 同款出位方式）。
        private static FrameworkElement BuildPortRow(PortSite port, string label)
        {
            var dot = new Ellipse
            {
                Width = 10, Height = 10,
                Fill = new SolidColorBrush(PortColor(port.DataType)),
                Stroke = FlowResource("Surface"), StrokeThickness = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var text = new TextBlock
            {
                Text = label, ToolTip = $"{label} · {port.DataType}", FontSize = 12,
                MaxWidth = 86, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = FlowResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            StackPanel content;
            if (port.IsOutput)
            {
                content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                text.Margin = new Thickness(0, 0, 4, 0);
                dot.Margin = new Thickness(0, 0, -9, 0);
                content.Children.Add(text);
                content.Children.Add(dot);
            }
            else
            {
                content = new StackPanel { Orientation = Orientation.Horizontal };
                dot.Margin = new Thickness(-9, 0, 4, 0);
                content.Children.Add(dot);
                content.Children.Add(text);
            }
            var row = new Border
            {
                MinHeight = PortRowStep,   // 行距即锚点间距，端口行正好落在连线锚点上
                Padding = new Thickness(port.IsOutput ? 4 : 9, 0, port.IsOutput ? 9 : 4, 0),
                Tag = port,
                Child = content,
            };
            port.Element = row;
            port.Dot = dot;   // P1-1: 锚点实测的测量对象就是端口圆点本身
            if (port.IsOutput) row.Cursor = Cursors.Cross;   // 可拖出连线的手势提示
            return row;
        }

        private static Color PortColor(string dataType) => dataType switch
        {
            "text" => Color.FromRgb(0x3C, 0x8D, 0x78),
            "json" => Color.FromRgb(0x3C, 0x76, 0x98),
            "image" => Color.FromRgb(0xB8, 0x4A, 0x38),
            "asset" => Color.FromRgb(0xA0, 0x7B, 0x39),
            "report" => Color.FromRgb(0x80, 0x67, 0xA5),
            "boolean" => Color.FromRgb(0xD0, 0xC6, 0x5E),
            _ => Color.FromRgb(0x77, 0x84, 0x7C),
        };
    }

    // 端口站点：节点内一个可命中的输入/输出端口，携带建边校验所需的全部信息；
    // Element 由 BuildPortRow 回填为端口行 Border，Dot 回填为端口圆点（锚点实测
    // 的测量对象），Key 生成锚点缓存键（输入/输出端口 id 可能重名，须带方向）。
    private sealed class PortSite
    {
        public required WorkflowNode Node { get; init; }
        public required string Id { get; init; }
        public required string DataType { get; init; }
        public required bool IsOutput { get; init; }
        public int Index { get; init; }
        public FrameworkElement Element { get; internal set; } = null!;
        public Ellipse? Dot { get; internal set; }

        internal static string Key(string portId, bool isOutput) => (isOutput ? "o:" : "i:") + portId;
    }

    private sealed record WorkflowEdge(string Source, string SourcePort, string Target, string TargetPort);
}
