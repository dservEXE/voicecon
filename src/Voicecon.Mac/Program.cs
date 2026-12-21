using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace Voicecon;

public sealed class MacApp : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--self-test")) return SelfTest.Run();
        return AppBuilder.Configure<MacApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                bool test = desktop.Args?.Contains("--ui-test") == true;
                var window = new MacWindow(test);
                desktop.MainWindow = window;
                desktop.Exit += (_, _) => window.Stop(test);
            }
            catch (Exception ex)
            {
                if (desktop.Args?.Contains("--ui-test") == true) throw;
                AppLog.Error("Запуск", ex);
                desktop.MainWindow = new Window { Title = "Voicecon", Width = 480, Height = 190,
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24) } };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed partial class MacWindow : Window
{
    private readonly Settings settings = Settings.Load();
    private readonly ContactBook contacts = new();
    private readonly ChatStore chat = new();
    private readonly GroupBook groups = new();
    private readonly CallMailbox mail;
    private readonly PresenceService presence;
    private readonly StackPanel sidebar = Column(), messages = Column(), incoming = Column(), controls = Row(), streams = Row();
    private readonly TextBlock heading = Label("Выберите друга", 24), status = Label("Подключаемся…"), call = Label("");
    private readonly TextBox compose = new() { Watermark = "Сообщение", MaxLength = 900 };
    private readonly ScrollViewer history = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly HashSet<string> unread = [];
    private VoiceRoom? room;
    private string? selected, active;
    private bool stopped, muted, deaf, preparing;
    private (FriendCard Friend, CallSignal Signal, long Until)? pending;
    private readonly Dictionary<string, (FriendCard Friend, string Slot, long Until)> outgoing = [];
    [DllImport("VoiceconNative")] private static extern void alertUser();
    private static StackPanel Row() => new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private static StackPanel Column() => new() { Spacing = 10 };
    private static TextBlock Label(string text, int size = 14) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };
    private Button ActionButton(string title, Func<Task> action, string? color = null)
    {
        var b = new Button { Content = title, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9) };
        if (color != null) b.Background = Brush.Parse(color);
        b.Click += async (_, _) => await Guard(action);
        return b;
    }
    private Button Button(string title, Action action, string? color = null) =>
        ActionButton(title, () => { action(); return Task.CompletedTask; }, color);
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { status.Text = ex.Message; AppLog.Error("Voicecon", ex); }
    }
    private void Post(Action action) => Dispatcher.UIThread.Post(() =>
    {
        if (!stopped) _ = Guard(() => { action(); return Task.CompletedTask; });
    });
    private FriendCard Own => contacts.OwnCard(settings.Name, settings.SignalingServer);
    private string TitleFor(string? key) => key == null ? "Добавьте друга по коду" : key.StartsWith("g:")
        ? groups.Find(key[2..])?.Name ?? "Группа" : contacts.Friends.Find(f => f.Id == key[2..])?.Name ?? "Друг";

    public MacWindow(bool test)
    {
        Title = "Voicecon"; Width = 1030; Height = 710; MinWidth = 860; MinHeight = 600;
        Background = Brush.Parse("#17181F");
        mail = new CallMailbox(contacts, Own) { Since = settings.MailboxSince };
        presence = new PresenceService(Own);
        var profile = new TextBox { Text = settings.Name, Watermark = "Имя", MaxLength = 24 };
        var code = new TextBox { Watermark = "Код друга VCF1.…", MaxLength = 4000 };
        var left = new DockPanel { Margin = new Thickness(16) };
        var tools = Column();
        tools.Children.Add(Label("Voicecon", 26));
        tools.Children.Add(profile);
        tools.Children.Add(ActionButton("Скопировать мой код", async () =>
        {
            SaveName();
            if (Clipboard != null) await Clipboard.SetTextAsync(Own.Encode());
            status.Text = "Код скопирован";
        }));
        void SaveName()
        {
            var name = profile.Text?.Trim();
            if (string.IsNullOrEmpty(name)) { profile.Text = settings.Name; return; }
            if (settings.Name == name) return;
            settings.Name = name; settings.Save(); mail.SyncNames(name, changed: true);
        }
        profile.LostFocus += (_, _) => _ = Guard(() => { SaveName(); return Task.CompletedTask; });
        tools.Children.Add(code);
        tools.Children.Add(Button("+ Добавить друга", () =>
        {
            var friend = FriendCard.Decode(code.Text ?? "");
            contacts.Add(friend); code.Text = "";
            presence.SetFriends(contacts.Friends); mail.SyncNames(settings.Name, friend);
            SelectChat("f:" + friend.Id);
        }));
        tools.Children.Add(Label("ДРУЗЬЯ И ГРУППЫ", 12));
        DockPanel.SetDock(tools, Dock.Top); left.Children.Add(tools);
        left.Children.Add(new ScrollViewer { Content = sidebar, Margin = new Thickness(0, 10, 0, 0) });
        var right = new DockPanel { Margin = new Thickness(22) };
        var top = Column();
        foreach (var item in new Control[] { incoming, heading, call, controls, streams }) top.Children.Add(item);
        DockPanel.SetDock(top, Dock.Top); right.Children.Add(top);
        var bottom = Column(); bottom.Children.Add(status);
        var input = new DockPanel();
        var send = ActionButton("Отправить", SendText, "#5550C9");
        DockPanel.SetDock(send, Dock.Right); input.Children.Add(send); input.Children.Add(compose);
        compose.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; await Guard(SendText); } };
        bottom.Children.Add(input); DockPanel.SetDock(bottom, Dock.Bottom); right.Children.Add(bottom);
        history.Content = messages; history.Margin = new Thickness(0, 14); right.Children.Add(history);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("258,*") };
        grid.Children.Add(new Border { Background = Brush.Parse("#222430"), Child = left });
        Grid.SetColumn(right, 1); grid.Children.Add(right); Content = grid;
        mail.ConnectivityChanged += ready => Post(() =>
        {
            status.Text = ready ? "В сети" : "Нет соединения с сервисом доставки";
            if (ready) mail.SyncNames(settings.Name);
        });
        mail.Received += (friend, signal) => Post(() => _ = Guard(() => Receive(friend, signal)));
        mail.SinceChanged += t => Post(() => settings.MailboxSince = Math.Max(t, settings.MailboxSince));
        presence.Changed += _ => Post(RefreshFriends);
        timer.Tick += (_, _) => Tick();
        Opened += (_, _) =>
        {
            SelectChat(contacts.Friends.FirstOrDefault() is { } friend ? "f:" + friend.Id : null);
            if (test)
            {
                DispatcherTimer.RunOnce(() => { Console.WriteLine("PASS main window"); Close(); }, TimeSpan.FromSeconds(1));
                return;
            }
            mail.Start(); presence.Start(contacts.Friends, settings.ShowOnlineStatus); timer.Start();
        };
    }

    private void RefreshFriends()
    {
        sidebar.Children.Clear();
        void Add(string key, string suffix)
        {
            var button = Button((unread.Contains(key) ? "● " : "") + TitleFor(key) + suffix, () => SelectChat(key),
                selected == key ? "#4948A0" : "#2D303D");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            sidebar.Children.Add(button);
        }
        foreach (var g in groups.Groups) Add("g:" + g.Id, " · группа");
        foreach (var friend in contacts.Friends)
            Add("f:" + friend.Id, presence.Get(friend.Id).Status switch
            {
                PresenceStatus.InCall => " · в звонке", PresenceStatus.Online => " · в сети", _ => ""
            });
        heading.Text = TitleFor(selected);
    }
    private void SelectChat(string? key)
    {
        selected = key;
        if (key != null) unread.Remove(key);
        RefreshFriends(); UpdateCall(); ShowHistory();
    }
    private void ShowHistory()
    {
        messages.Children.Clear();
        if (selected == null) return;
        foreach (var line in chat.LoadRecent(selected, 200))
        {
            var block = Column();
            var author = Label($"{line.Name}   {line.Time.LocalDateTime:HH:mm}", 12);
            author.Foreground = Brush.Parse("#C0C3EF");
            block.Children.Add(author);
            block.Children.Add(new SelectableTextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap });
            messages.Children.Add(new Border { Child = block, MaxWidth = 490, Padding = new Thickness(14, 9),
                CornerRadius = new CornerRadius(13), HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Background = Brush.Parse(line.Mine ? "#393967" : "#292C38") });
        }
        Dispatcher.UIThread.Post(history.ScrollToEnd, DispatcherPriority.Background);
    }
    private void Append(string key, ChatRecord line)
    {
        chat.Append(key, line);
        if (key == selected) ShowHistory();
        else { unread.Add(key); RefreshFriends(); }
    }
    private IEnumerable<FriendCard> Members(string key) => key.StartsWith("f:")
        ? contacts.Friends.Where(f => f.Id == key[2..])
        : contacts.Friends.Where(f => groups.Find(key[2..])?.Members.Contains(f.Id) == true);
    private async Task SendText()
    {
        var text = compose.Text?.Trim();
        if (selected is not { } key || string.IsNullOrEmpty(text)) return;
        if (room is { CanChat: true } && active == key) { room.SendChat(text); compose.Text = ""; return; }
        var id = Guid.NewGuid().ToString("N");
        var group = key.StartsWith("g:") ? key[2..] : null;
        var targets = Members(key).ToArray();
        if (targets.Length == 0) throw new InvalidOperationException("Нет получателей");
        foreach (var friend in targets)
            await mail.SendAsync(friend, CallSignal.Create("msg", id, text, group, group == null ? null : TitleFor(key)), true);
        if (compose.Text?.Trim() == text) compose.Text = "";
        Append(key, new ChatRecord(id, settings.Name, text, true, DateTimeOffset.Now));
    }

    private void Tick()
    {
        if (pending is { } p)
        {
            if (Environment.TickCount64 >= p.Until) ClearPending();
            else if ((p.Until - Environment.TickCount64) / 1000 % 4 == 0) alertUser();
        }
        foreach (var (id, invitation) in outgoing.ToArray())
        {
            if (Environment.TickCount64 < invitation.Until) continue;
            outgoing.Remove(id);
            room?.CancelInvite(invitation.Slot);
        }
        if (room != null && (room.IsDisposed || (!preparing && outgoing.Count == 0 && room.ConnectedCount == 0 && !room.WaitingForAnswer && room.IsHost))) End();
    }
    private void ClearPending()
    {
        pending = null; incoming.Children.Clear(); Topmost = false; UpdateCall();
    }
    private async Task Receive(FriendCard friend, CallSignal signal)
    {
        if (signal.Kind is "profile" or "profile-query")
        {
            if (mail.ApplyProfile(friend, signal, settings.Name)) RefreshFriends();
            return;
        }
        string Conversation() => signal.Group is { } group
            ? "g:" + groups.Upsert(group, signal.Title ?? "Группа", [friend.Id]).Id : "f:" + friend.Id;
        if (signal.Kind == "msg" && signal.Code is { } text)
        {
            var key = Conversation();
            if (chat.State(key, signal.Id) != MessageState.None) return;
            Append(key, new ChatRecord(signal.Id, friend.Name, text, false, DateTimeOffset.FromUnixTimeSeconds(signal.Time)));
            chat.SetState(key, signal.Id, MessageState.Received, friend.Id);
            await mail.SendAsync(friend, CallSignal.Create("rcpt", Guid.NewGuid().ToString("N"),
                new Receipt(false, [signal.Id]).Encode(), signal.Group), true);
            return;
        }
        if (signal.Kind == "offer" && signal.Code != null)
        {
            InviteCode.Decode(signal.Code);
            if (room != null || pending != null || preparing) { await mail.SendAsync(friend, CallSignal.Create("busy", signal.Id)); return; }
            pending = (friend, signal, Environment.TickCount64 + 45000);
            incoming.Children.Add(Label(friend.Name + " звонит вам", 22));
            var buttons = Row();
            buttons.Children.Add(ActionButton("Принять", async () =>
            {
                if (pending?.Signal.Id != signal.Id || preparing) return;
                preparing = true;
                try
                {
                    if (await Task.Run(MacAudio.microphoneAllowed) == 0) throw new IOException("Разрешите доступ к микрофону");
                    if (pending?.Signal.Id != signal.Id || stopped) return;
                    ClearPending();
                    var current = BeginCall(Conversation());
                    var answer = await current.UseCodeAsync(signal.Code);
                    if (room == current) await mail.SendAsync(friend, CallSignal.Create("answer", signal.Id, answer));
                }
                catch { ClearPending(); End(); await mail.SendAsync(friend, CallSignal.Create("reject", signal.Id)); throw; }
                finally { preparing = false; UpdateCall(); }
            }, "#22754D"));
            buttons.Children.Add(ActionButton("Отклонить", async () =>
            {
                ClearPending(); await mail.SendAsync(friend, CallSignal.Create("reject", signal.Id));
            }, "#AD394C"));
            incoming.Children.Add(buttons);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Topmost = true; Activate(); alertUser(); UpdateCall();
        }
        else if (signal.Kind == "cancel" && pending is { } p && p.Signal.Id == signal.Id && p.Friend.Id == friend.Id) ClearPending();
        else if (outgoing.TryGetValue(signal.Id, out var invite) && invite.Friend.Id == friend.Id)
        {
            if (signal.Kind == "answer" && signal.Code != null)
            {
                room?.AcceptAnswer(invite.Slot, signal.Code);
                outgoing.Remove(signal.Id);
            }
            else if (signal.Kind is "reject" or "busy")
            {
                outgoing.Remove(signal.Id); room?.CancelInvite(invite.Slot);
                status.Text = friend.Name + (signal.Kind == "busy" ? " занят" : " отклонил звонок");
            }
        }
    }

    private VoiceRoom BeginCall(string key)
    {
        active = key;
        var current = room = new VoiceRoom(settings, -1, -1);
        current.SetOwnAvatar(contacts.Id, null, null);
        current.Changed += UpdateCall;
        current.Status += message => status.Text = message;
        current.Error += message => status.Text = message;
        current.ChatReceived += line => Append(key, new ChatRecord(line.Id, line.Name, line.Text, line.IsMine, line.Time));
        current.StreamsChanged += UpdateStreams;
        current.VideoReceived += ReceiveFrame;
        presence.SetInCall(true);
        SelectChat(key);
        return current;
    }
    private async Task Dial()
    {
        if (selected is not { } key || preparing || room != null || pending != null) return;
        preparing = true;
        try
        {
            if (await Task.Run(MacAudio.microphoneAllowed) == 0) throw new IOException("Разрешите доступ к микрофону в настройках macOS.");
            if (stopped) return;
            var current = BeginCall(key);
            if (key.StartsWith("g:")) current.SetGroup(key[2..], TitleFor(key));
            foreach (var friend in Members(key).Take(5).ToArray())
            {
                if (current != room) return;
                var (slot, code) = await current.CreateInviteSlotAsync();
                if (current != room) return;
                var id = Guid.NewGuid().ToString("N");
                outgoing[id] = (friend, slot, Environment.TickCount64 + 70000);
                await mail.SendAsync(friend, CallSignal.Create("offer", id, code, current.GroupId, current.GroupTitle));
            }
        }
        catch { End(); throw; }
        finally { preparing = false; UpdateCall(); }
    }
    private void UpdateCall()
    {
        controls.Children.Clear(); call.Text = "";
        if (room is null)
        {
            if (selected != null && pending == null && !preparing) controls.Children.Add(ActionButton("Позвонить", Dial, "#5550C9"));
            return;
        }
        call.Text = room.ConnectedCount == 0 ? "Вызов · " + TitleFor(active) : string.Join(" · ", room.ParticipantNames);
        controls.Children.Add(Button(muted ? "Вкл. микрофон" : "Выкл. микрофон", () => { muted = !muted; room?.SetMuted(muted, deaf); UpdateCall(); }));
        controls.Children.Add(Button(deaf ? "Вкл. звук" : "Выкл. звук", () => { deaf = !deaf; room?.SetMuted(muted, deaf); UpdateCall(); }));
        if (room.ConnectedCount > 0) controls.Children.Add(ActionButton(sharing == null ? "Экран" : "Стоп показ", ToggleShare));
        controls.Children.Add(Button("Завершить", End, "#AD394C"));
    }
    private void End()
    {
        foreach (var (id, invite) in outgoing) _ = Guard(() => mail.SendAsync(invite.Friend, CallSignal.Create("cancel", id)));
        outgoing.Clear(); StopMedia(); room?.Dispose(); room = null;
        active = null; muted = deaf = false; presence.SetInCall(false); UpdateCall();
    }
    public void Stop(bool test)
    {
        if (stopped) return;
        stopped = true; timer.Stop(); End(); if (!test) presence.PublishOffline(TimeSpan.FromSeconds(1));
        mail.Dispose(); presence.Dispose(); contacts.Dispose(); settings.Save();
    }
}
