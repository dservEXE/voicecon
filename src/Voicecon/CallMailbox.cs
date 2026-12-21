using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Voicecon;

/// <summary>One idle websocket for encrypted call invitations and offline chat messages. Never transports media.</summary>
public sealed class CallMailbox : IDisposable
{
    private readonly ContactBook book;
    private readonly FriendCard own;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly HashSet<string> seen = [];
    private Task? listener;
    public bool Connected { get; private set; }
    public event Action<bool>? ConnectivityChanged;
    public event Action<FriendCard, CallSignal>? Received;
    /// <summary>Unix time of the newest delivery event seen; the next connection asks only for what came after it.</summary>
    public long Since { get; set; }
    public event Action<long>? SinceChanged;
    public CallMailbox(ContactBook book, FriendCard own) { this.book = book; this.own = own; }
    public void Start() => listener ??= Task.Run(Listen);
    /// <param name="keep">Let the service hold the message for an offline friend (chat). Call signals are never stored.</param>
    public async Task SendAsync(FriendCard friend, CallSignal signal, bool keep = false)
    {
        var body = book.Seal(friend, signal);
        if (Encoding.UTF8.GetByteCount(body) > 4000) throw new InvalidOperationException("Слишком большой сетевой код для доставки. Используйте подключение по коду или свой сервис ntfy с увеличенным лимитом.");
        using var request = new HttpRequestMessage(HttpMethod.Post, friend.Server + "/" + friend.Inbox) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };
        if (!keep) request.Headers.Add("Cache", "no");
        request.Headers.Add("Firebase", "no");
        using var response = await http.SendAsync(request, lifetime.Token);
        if ((int)response.StatusCode == 429) throw new InvalidOperationException("Сервис доставки временно ограничил запросы. Подождите или используйте подключение по коду.");
        response.EnsureSuccessStatusCode();
    }
    // Called on the UI thread after connecting, adding a contact or editing our profile.
    // Never put names on the public presence feed. Older clients ignore these two signals.
    private readonly Dictionary<string, long> lastReply = [];
    private long? lastSync;
    public void SyncNames(string name, FriendCard? added = null, bool changed = false)
    {
        if (!Connected) return;
        var now = Environment.TickCount64;
        if (added is null && !changed && lastSync is long last && now - last < 60_000) return;
        if (added is null) lastSync = now;
        _ = SendProfiles(added is null ? book.Friends.ToArray() : [added], changed ? "profile" : "profile-query", name);
    }

    private async Task SendProfiles(FriendCard[] friends, string kind, string name)
    {
        foreach (var friend in friends)
        {
            if (lifetime.IsCancellationRequested || !book.Friends.Any(f => f.Id == friend.Id)) continue;
            try
            {
                await SendAsync(friend, CallSignal.Create(kind, Guid.NewGuid().ToString("N"), name));
                if (friends.Length > 1) await Task.Delay(250, lifetime.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
            {
                if (ex is InvalidOperationException || lifetime.IsCancellationRequested) return;
            }
        }
    }

    public bool ApplyProfile(FriendCard friend, CallSignal signal, string ownName)
    {
        if (signal.Kind is not ("profile-query" or "profile") || signal.Code is null) return false;
        var now = Environment.TickCount64;
        if (signal.Kind == "profile-query" && (!lastReply.TryGetValue(friend.Id, out var last) || now - last >= 10_000))
        {
            lastReply[friend.Id] = now;
            _ = SendProfiles([friend], "profile", ownName);
        }
        return book.Rename(friend.Id, signal.Code);
    }

    private async Task Listen()
    {
        var retry = 1;
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket(); socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(45);
                var since = Math.Max(Since, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ContactBook.MessageLifetimeSeconds);
                var uri = new UriBuilder(own.Server) { Scheme = "wss", Path = new Uri(own.Server).AbsolutePath.TrimEnd('/') + "/" + own.Inbox + "/ws", Query = "since=" + since }.Uri;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await socket.ConnectAsync(uri, timeout.Token); Connected = true; ConnectivityChanged?.Invoke(true); retry = 1;
                var bytes = new byte[8192];
                while (!lifetime.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    using var message = new MemoryStream(); WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), lifetime.Token);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (message.Length + result.Count > 16_384) throw new IOException("Oversized signaling event");
                        message.Write(bytes, 0, result.Count);
                    } while (!result.EndOfMessage);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    using var json = JsonDocument.Parse(message.ToArray());
                    if (!json.RootElement.TryGetProperty("event", out var kind) || kind.GetString() != "message" || !json.RootElement.TryGetProperty("message", out var body)) continue;
                    if (json.RootElement.TryGetProperty("time", out var time) && time.TryGetInt64(out var stamped) && stamped > Since) { Since = stamped; SinceChanged?.Invoke(stamped); }
                    var opened = book.Open(body.GetString() ?? ""); if (opened is not { } item) continue;
                    var stamp = item.Friend.Id + item.Signal.Kind + item.Signal.Id;
                    if (!seen.Add(stamp)) continue; if (seen.Count > 512) { seen.Clear(); seen.Add(stamp); }
                    Received?.Invoke(item.Friend, item.Signal);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException) { }
            Connected = false; ConnectivityChanged?.Invoke(false);
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, retry * 3)), lifetime.Token); } catch (OperationCanceledException) { break; }
            retry++;
        }
    }
    public void Dispose() { lifetime.Cancel(); http.Dispose(); }
}
