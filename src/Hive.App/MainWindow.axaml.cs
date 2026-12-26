using System.Collections.ObjectModel;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hive.Core;
using Microsoft.AspNetCore.SignalR.Client;

namespace Hive.Desktop;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = new() { BaseAddress = new Uri("http://127.0.0.1:5080/") };
    private HubConnection? _hub;
    private string? _access;
    private string? _refresh;
    private const string RoomId = "11111111-1111-1111-1111-111111111111";
    private string _page = "chat";

    public MainWindow()
    {
        InitializeComponent();
        var configuredHub = Environment.GetEnvironmentVariable("HIVE_HUB_URL");
        if (!string.IsNullOrWhiteSpace(configuredHub)) _http.BaseAddress = new Uri(configuredHub);
        HubUrl.Text = _http.BaseAddress.ToString();
        if (OperatingSystem.IsAndroid())
        {
            Width = double.NaN; Height = double.NaN; MinWidth = 0; MinHeight = 0;
        }
        _access = Environment.GetEnvironmentVariable("HIVE_ACCESS_TOKEN");
        _refresh = Environment.GetEnvironmentVariable("HIVE_REFRESH_TOKEN");
        if (_access is not null) _ = StartAsync();
        else ShowLogin();
    }

    private void ShowLogin() { LoginPage.IsVisible = true; ChatPage.IsVisible = false; ManagementPage.IsVisible = false; }
    private async Task StartAsync()
    {
        LoginPage.IsVisible = false; ChatPage.IsVisible = _page == "chat"; ManagementPage.IsVisible = _page != "chat";
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _access);
        try
        {
            _hub = new HubConnectionBuilder().WithUrl(_http.BaseAddress + "hubs/observer", o => o.AccessTokenProvider = async () => _access ?? "")
                .WithAutomaticReconnect().Build();
            _hub.On<JsonElement>("Event", e => { var type = e.GetProperty("type").GetString(); var p = e.GetProperty("payload"); if (type is "chat.message" or "chat.message.finalized") { var m = p.TryGetProperty("message", out var nested) ? nested : p; if (m.GetProperty("roomId").GetGuid() == Guid.Parse(RoomId)) _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Append(m)); } if (type == "task.updated" && _page == "board") _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(LoadManagementAsync); });
            _hub.On<JsonElement>("MessageStream", d => Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateStream(d)));
            _hub.Reconnected += async _ => { await _hub.InvokeAsync("SubscribeRoom", RoomId); await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(LoadMessagesAsync); };
            await _hub.StartAsync();
            await _hub.InvokeAsync("SubscribeRoom", RoomId);
            ConnectionStatus.Text = "● 实时已连接";
            if (_page == "chat") await LoadMessagesAsync(); else await LoadManagementAsync();
        }
        catch (Exception ex) { ConnectionStatus.Text = "连接失败"; LoginError.Text = ex.Message; ShowLogin(); }
    }

    private async void Login_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!Uri.TryCreate(HubUrl.Text, UriKind.Absolute, out var hubUrl) || hubUrl.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("Hub 地址必须是有效的 http/https URL");
            _http.BaseAddress = hubUrl;
            var response = await _http.PostAsJsonAsync("api/auth/login", new { username = Username.Text, password = Password.Text });
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("用户名或密码错误");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            _access = doc.RootElement.GetProperty("accessToken").GetString(); _refresh = doc.RootElement.GetProperty("refreshToken").GetString();
            await StartAsync();
        }
        catch (Exception ex) { LoginError.Text = ex.Message; }
    }

    private async Task CallAuthAsync()
    {
        if (_refresh is null) throw new InvalidOperationException("登录已过期");
        var response = await _http.PostAsJsonAsync("api/auth/refresh", new { refreshToken = _refresh });
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("请重新登录");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        _access = doc.RootElement.GetProperty("accessToken").GetString(); _refresh = doc.RootElement.GetProperty("refreshToken").GetString();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _access);
    }

    private async Task<JsonElement> ApiAsync(string path, HttpMethod? method = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, "api" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await _http.SendAsync(request);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            await CallAuthAsync();
            using var retry = new HttpRequestMessage(method ?? HttpMethod.Get, "api" + path);
            if (body is not null) retry.Content = JsonContent.Create(body);
            response.Dispose(); response = await _http.SendAsync(retry);
        }
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(text);
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task LoadMessagesAsync()
    {
        var messages = await ApiAsync($"/rooms/{RoomId}/messages?limit=80");
        Messages.Children.Clear();
        foreach (var message in messages.EnumerateArray()) Append(message);
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => ChatScroll.ScrollToEnd());
    }

    private void Append(JsonElement m)
    {
        var mine = m.GetProperty("senderId").GetString() == "user";
        var name = m.GetProperty("senderName").GetString() ?? "?";
        var content = m.GetProperty("content").GetString() ?? "";
        var panel = new StackPanel { Spacing = 3, MaxWidth = 640 };
        if (mine) panel.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var meta = new TextBlock { Text = name + "  " + DateTimeOffset.Now.ToString("HH:mm"), FontSize = 11, Foreground = Brushes.Gray };
        var bubble = new Border { Background = new SolidColorBrush(mine ? Color.Parse("#E9EEE6") : Color.Parse("#FFFFFF")), BorderBrush = new SolidColorBrush(Color.Parse("#E5E6DF")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14,10), Child = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap } };
        panel.Children.Add(meta); panel.Children.Add(bubble); Messages.Children.Add(panel);
    }

    private void UpdateStream(JsonElement d)
    {
        var id = d.GetProperty("messageId").GetGuid().ToString();
        if (Messages.Tag is not Dictionary<string, Border> map) { map = new(); Messages.Tag = map; }
        if (!map.TryGetValue(id, out var bubble))
        {
            var panel = new StackPanel { Spacing = 3, MaxWidth = 640 };
            panel.Children.Add(new TextBlock { Text = "员工输出中…", FontSize = 11, Foreground = Brushes.Gray });
            bubble = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.Parse("#496B4E")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14,10), Child = new TextBlock { Text = "", TextWrapping = TextWrapping.Wrap } };
            panel.Children.Add(bubble); Messages.Children.Add(panel); map[id] = bubble;
        }
        if (bubble.Child is TextBlock text) text.Text = d.GetProperty("content").GetString();
        ChatScroll.ScrollToEnd();
    }

    private async void Nav_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        _page = b.Name?.Replace("Nav", "").ToLowerInvariant() ?? "chat";
        ChatPage.IsVisible = _page == "chat"; ManagementPage.IsVisible = _page != "chat";
        PageTitle.Text = b.Content?.ToString() ?? "Project Hive";
        PageSubtitle.Text = _page == "chat" ? "秘书与员工在这里自然协作" : "实时状态与集中管理";
        try { if (_page == "chat") await LoadMessagesAsync(); else await LoadManagementAsync(); } catch (Exception ex) { LoginError.Text = ex.Message; }
    }

    private async Task LoadManagementAsync()
    {
        ManagementContent.Children.Clear();
        string path = _page switch { "board" => "/blackboard", "nodes" => "/nodes", "agents" => "/agents", "automations" => "/automations", "models" => "/models", _ => "/runs" };
        var data = await ApiAsync(path);
        if (_page == "board")
        {
            AddSection("任务 Blackboard");
            foreach (var task in data.GetProperty("tasks").GetProperty("items").EnumerateArray()) AddItem(task.GetProperty("title").GetString() ?? "", $"{task.GetProperty("status").GetString()} · {task.GetProperty("assigneeId").GetString() ?? "未分配"}", task.GetProperty("description").GetString() ?? "");
            AddSection("共享留言");
            foreach (var note in data.GetProperty("notes").EnumerateArray()) AddItem(note.GetProperty("authorId").GetString() ?? "", "", note.GetProperty("content").GetString() ?? "");
            return;
        }
        AddSection(PageTitle.Text ?? "状态");
        if (_page == "settings")
        {
            var approvals = await ApiAsync("/approvals");
            if (approvals.ValueKind == JsonValueKind.Array)
                foreach (var approval in approvals.EnumerateArray())
                {
                    AddItem(approval.GetProperty("toolName").GetString() ?? "审批", approval.GetProperty("status").GetString() ?? "", approval.GetProperty("argumentsJson").GetString() ?? "");
                    var decide = new Button { Content = "批准或拒绝", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
                    decide.Click += async (_, _) =>
                    {
                        var choice = await PromptWindow.AskAsync(this, "工具审批", "输入“批准”或“拒绝”");
                        if (choice != "批准" && choice != "拒绝") return;
                        var id = approval.GetProperty("id").GetGuid();
                        await ApiAsync($"/approvals/{id}/decide?approved={choice == "批准"}", HttpMethod.Post);
                        await LoadManagementAsync();
                    };
                    ManagementContent.Children.Add(decide);
                }
        }
        foreach (var item in data.EnumerateArray())
        {
            var title = item.TryGetProperty("name", out var n) ? n.GetString() : item.TryGetProperty("agentId", out var a) ? a.GetString() : item.TryGetProperty("nodeId", out var node) ? node.GetString() : item.GetProperty("id").GetString();
            var detail = item.TryGetProperty("status", out var s) ? s.GetString() : item.TryGetProperty("model", out var model) ? model.GetString() : "";
            AddItem(title ?? "", detail ?? "", item.GetRawText());
        }
    }

    private void AddSection(string title) => ManagementContent.Children.Add(new TextBlock { Text = title, Classes = { "section" } });
    private void AddItem(string title, string badge, string detail)
    {
        var border = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.Parse("#E5E6DF")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16) };
        var panel = new StackPanel { Spacing = 5 };
        panel.Children.Add(new TextBlock { Text = title + (string.IsNullOrEmpty(badge) ? "" : "   " + badge), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(detail)) panel.Children.Add(new TextBlock { Text = detail.Length > 1200 ? detail[..1200] + "…" : detail, Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        border.Child = panel; ManagementContent.Children.Add(border);
        if (_page == "nodes" && !string.IsNullOrEmpty(title))
        {
            var run = new Button { Content = "执行命令", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            run.Click += async (_, _) =>
            {
                var command = await PromptWindow.AskAsync(this, "Node 执行", $"在 {title} 上执行命令");
                if (string.IsNullOrWhiteSpace(command)) return;
                try
                {
                    var created = await ApiAsync($"/nodes/{Uri.EscapeDataString(title)}/executions", HttpMethod.Post, new { command, timeoutSeconds = 120 });
                    var id = created.GetProperty("executionId").GetGuid();
                    for (var i = 0; i < 120; i++)
                    {
                        await Task.Delay(500);
                        var result = await ApiAsync($"/executions/{id}");
                        if (result.GetProperty("status").GetString() == "done")
                        {
                            await PromptWindow.AskAsync(this, "执行结果", $"exit {result.GetProperty("exitCode")}\n{result.GetProperty("stdout").GetString()}\n{result.GetProperty("stderr").GetString()}", "关闭");
                            return;
                        }
                    }
                }
                catch (Exception ex) { await PromptWindow.AskAsync(this, "执行失败", ex.Message, "关闭"); }
            };
            ManagementContent.Children.Add(run);
        }
    }

    private async void Send_Click(object? sender, RoutedEventArgs e) => await SendAsync();
    private async Task SendAsync()
    {
        var content = MessageInput.Text?.Trim(); if (string.IsNullOrEmpty(content)) return;
        MessageInput.Text = "";
        try { await ApiAsync($"/rooms/{RoomId}/messages", HttpMethod.Post, new { content }); await LoadMessagesAsync(); } catch (Exception ex) { LoginError.Text = ex.Message; MessageInput.Text = content; }
    }
    private async void MessageInput_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter && (KeyModifiers.Control & e.KeyModifiers) == 0) { e.Handled = true; await SendAsync(); } }
    private void Theme_Click(object? sender, RoutedEventArgs e) => App.ToggleTheme();
    private async void Logout_Click(object? sender, RoutedEventArgs e) { if (_hub is not null) await _hub.StopAsync(); _access = null; _refresh = null; _http.DefaultRequestHeaders.Authorization = null; ShowLogin(); }

    protected override void OnClosed(EventArgs e) { _hub?.DisposeAsync().AsTask().GetAwaiter().GetResult(); _http.Dispose(); base.OnClosed(e); }
}
