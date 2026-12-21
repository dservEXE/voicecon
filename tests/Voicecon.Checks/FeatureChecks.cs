using System.Text.Json.Nodes;
using Voicecon;
using System.Reflection;
using System.Collections.Concurrent;

internal static class FeatureChecks
{
    public static void CheckIdentityAndVideo()
    {
        using var profiles = new Profiles(); var a = profiles.A; var b = profiles.B;
        var alice = a.OwnCard("Алиса 😎", "https://ntfy.sh"); var bob = b.OwnCard("Боб", "https://ntfy.sh");
        Require(FriendCard.Decode(alice.Encode()) == alice, "Friend code roundtrip");
        a.Add(bob); b.Add(alice); var id = Guid.NewGuid().ToString("N");
        var sealedMessage = a.Seal(bob, CallSignal.Create("offer", id, "private-test-code"));
        var opened = b.Open(sealedMessage); Require(opened?.Friend.Id == alice.Id && opened?.Signal.Code == "private-test-code", "Encrypted invitation");
        var json = JsonNode.Parse(sealedMessage)!; var bytes = Convert.FromBase64String(json["C"]!.GetValue<string>()); bytes[0] ^= 1; json["C"] = Convert.ToBase64String(bytes);
        Require(b.Open(json.ToJsonString()) is null, "Tampered invitation must fail authentication");
        Require(a.Open(sealedMessage) is null, "Wrong recipient must fail authentication");
        Require(b.Open(a.Seal(bob, new CallSignal("offer", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120))) is null, "Expired invitation");
        Require(b.Open(a.Seal(bob, new CallSignal("offer", id, long.MinValue))) is null, "Malformed timestamp");
        // Offline chat: a full-length Cyrillic message fits the delivery limit, may wait up to 12 hours, and older ones are dropped.
        var letter = string.Concat(Enumerable.Repeat("Привет, заходи вечером! ", 60))[..ContactBook.OfflineMessageLimit];
        var mail = a.Seal(bob, CallSignal.Create("msg", id, letter)); Require(System.Text.Encoding.UTF8.GetByteCount(mail) < 4000, "Offline message fits the delivery limit");
        Require(b.Open(mail)?.Signal.Code == letter, "Offline message round trip");
        Require(b.Open(a.Seal(bob, new CallSignal("msg", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10 * 3600, "ждёт"))) is not null, "Waiting message accepted");
        Require(b.Open(a.Seal(bob, new CallSignal("msg", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 14 * 3600, "старое"))) is null, "Stale message dropped");
        Require(b.Open(a.Seal(bob, new CallSignal("msg", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "ab"))) ?.Signal.Code == "ab", "Control characters stripped");
        var ids = Enumerable.Range(0, Receipt.MaxIds).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        var receiptMail = a.Seal(bob, CallSignal.Create("rcpt", id, new Receipt(true, ids).Encode(), Guid.NewGuid().ToString("N"), "Команда"));
        Require(System.Text.Encoding.UTF8.GetByteCount(receiptMail) < 4000 && b.Open(receiptMail) is { } openedReceipt && Receipt.Parse(openedReceipt.Signal.Code) is { Read: true } parsed && parsed.Ids.SequenceEqual(ids), "A full read receipt fits the delivery limit and round-trips");
        Require(b.Open(a.Seal(bob, CallSignal.Create("rcpt", id, "x:" + ids[0]))) is null && b.Open(a.Seal(bob, CallSignal.Create("rcpt", id, "d:not-an-id"))) is null && Receipt.Parse("d:" + string.Join(',', ids.Append(ids[0]))) is null, "Malformed receipts are dropped");
        Require(b.Open(a.Seal(bob, new CallSignal("rcpt", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10 * 3600, "d:" + ids[0]))) is not null, "A receipt may wait on the service like a message");
        using (var reload = new ContactBook(profiles.First)) Require(reload.Id == a.Id && reload.Friends.Count == 1, "DPAPI identity and contact persistence");
        using (var mailbox = new CallMailbox(b, bob))
        {
            CallSignal? Profile(string text) => b.Open(a.Seal(bob, CallSignal.Create("profile", id, text)))?.Signal;
            Require(Profile(" ") is null && Profile("a\nb") is null && Profile(new string('a', 49)) is null, "Reject malformed profiles");
            Require(mailbox.ApplyProfile(alice, Profile("Новое имя")!, bob.Name), "Authenticated profile update");
            using var reopened = new ContactBook(profiles.Second);
            Require(reopened.Friends.Single() == alice with { Name = "Новое имя" }, "Only the name changes on disk");
            b.Remove(alice.Id);
            Require(!mailbox.ApplyProfile(alice, CallSignal.Create("profile", id, "Late"), bob.Name), "No resurrection after removal");
        }
        using var bitmap = new Bitmap(1920, 1080); using (var graphics = Graphics.FromImage(bitmap)) { graphics.Clear(Color.CornflowerBlue); graphics.FillRectangle(Brushes.Gold, 300, 100, 500, 300); }
        var packet = VideoCodec.Encode(bitmap, 2, 123, 1280, 720); using var decoded = VideoCodec.Decode(packet);
        Require(decoded.Width == 1280 && decoded.Height == 720 && packet.Length <= 48000 && VideoCodec.Sequence(packet) == 123, "Bounded JPEG video roundtrip");
        var rejected = false; try { VideoCodec.Decode([1, 0, 0, 0, 0, 4, 5]); } catch (FormatException) { rejected = true; } Require(rejected, "Malformed video must be rejected");
        Require(UiMotion.IsIdle, "Motion timer is stopped while idle");
        var icon = BrandIcon.CreateFile(); Require(BitConverter.ToUInt16(icon, 4) == 7 && BitConverter.ToUInt16(icon, 6 + 6) == 32, "Full-color multiresolution icon");
        Console.WriteLine("PASS contact codes, ECDH/AES-GCM invitations, tamper/recipient/expiry rejection, DPAPI persistence, bounded 720p video codec, idle animation timer");
    }
    public static async Task CheckMailbox()
    {
        using var profiles = new Profiles(); var a = profiles.A; var b = profiles.B;
        var alice = a.OwnCard("Synthetic A", "https://ntfy.sh"); var bob = b.OwnCard("Synthetic B", "https://ntfy.sh"); a.Add(bob); b.Add(alice);
        using var first = new CallMailbox(a, alice); using var second = new CallMailbox(b, bob);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Received += (_, signal) => completion.TrySetResult(signal.Code ?? ""); first.Start(); second.Start();
        var until = DateTime.UtcNow.AddSeconds(35);
        while (!first.Connected || !second.Connected) { if (DateTime.UtcNow > until) throw new TimeoutException("Public ntfy websocket could not connect"); await Task.Delay(100); }
        await first.SendAsync(bob, CallSignal.Create("offer", Guid.NewGuid().ToString("N"), "synthetic-encrypted-delivery-check"));
        var received = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15)); Require(received == "synthetic-encrypted-delivery-check", "Public delivery");
        // Offline chat: the message is posted while the recipient is not listening and arrives when it connects.
        var waiting = CallSignal.Create("msg", Guid.NewGuid().ToString("N"), "Синтетическое сообщение, пока друг не в сети");
        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5;
        await first.SendAsync(bob, waiting, keep: true);
        using var later = new CallMailbox(b, bob) { Since = since };
        var offline = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        later.Received += (_, signal) => { if (signal.Kind == "msg") offline.TrySetResult(signal.Code ?? ""); };
        await Task.Delay(1500); later.Start();
        Require(await offline.Task.WaitAsync(TimeSpan.FromSeconds(25)) == waiting.Code, "Offline message delivered after the recipient connects");
        Console.WriteLine("PASS public ntfy: two synthetic encrypted identities, websocket subscription and encrypted invitation delivery (not cached); encrypted offline chat message held by the service and delivered on connect; no user contacts, device capture or audio used");
    }
    public static async Task CheckCallFlow()
    {
        using var profiles = new Profiles(); var a = profiles.A; var b = profiles.B;
        var alice = a.OwnCard("Synthetic A", "https://ntfy.sh"); var bob = b.OwnCard("Synthetic B", "https://ntfy.sh"); a.Add(bob); b.Add(alice);
        using var formA = new MainForm(true, "graphite"); using var formB = new MainForm(true, "graphite");
        using var mailA = new CallMailbox(a, alice); using var mailB = new CallMailbox(b, bob);
        Set(formA, "contacts", a); Set(formB, "contacts", b); Set(formA, "mailbox", mailA); Set(formB, "mailbox", mailB);
        Get<Settings>(formA, "settings").Name = "Synthetic A"; Get<Settings>(formB, "settings").Name = "Synthetic B";
        var context = SynchronizationContext.Current!; var errors = new ConcurrentQueue<Exception>();
        mailA.Received += (friend, signal) => Post(formA, friend, signal); mailB.Received += (friend, signal) => Post(formB, friend, signal);
        mailA.Start(); mailB.Start(); await Wait(() => mailA.Connected && mailB.Connected, "mailboxes connected");
        await Call(formA, "CallFriendAsync", bob); await Wait(() => Has(formB, "incomingCall"), "incoming call delivered");
        await Call(formB, "AcceptIncomingAsync");
        await Wait(() => Get<VoiceRoom>(formA, "room").CanChat && Get<VoiceRoom>(formB, "room").CanChat, "accepted call connects");
        Get<TextBox>(formA, "chatInput").Text = "Full-flow chat 😎"; Invoke(formA, "SendMessage");
        await Wait(() => Get<List<VoiceRoom.ChatLine>>(formB, "chatHistory").Any(l => l.Text == "Full-flow chat 😎"), "main UI chat delivery");
        Invoke(formA, "EndCall"); await Wait(() => Field(formB, "room") is not VoiceRoom { IsDisposed: false }, "remote hangup");
        await Call(formA, "CallFriendAsync", bob); await Wait(() => Has(formB, "incomingCall"), "second incoming call"); Invoke(formB, "RejectIncoming");
        await Wait(() => Get<System.Collections.IDictionary>(formA, "outgoingCalls").Count == 0 && !Has(formB, "incomingCall"), "rejected call cleans state");
        await Call(formA, "CallFriendAsync", bob); await Wait(() => Has(formB, "incomingCall"), "third incoming call"); Invoke(formA, "EndCall");
        await Wait(() => !Has(formB, "incomingCall"), "caller cancellation clears ringing");
        Require(!formA.Visible && !formB.Visible && UiMotion.IsIdle, "Integration test must remain hidden and idle");
        Console.WriteLine("PASS full application call flow through public encrypted delivery: mutual contacts → dial → incoming → accept → WebRTC → emoji chat → hangup; reject and caller cancellation; no visible windows, notification playback, microphone, desktop or camera capture");

        void Post(MainForm form, FriendCard friend, CallSignal signal) => context.Post(async _ =>
        { if (form.IsDisposed) return; try { await (Task)Invoke(form, "OnSignal", friend, signal)!; } catch (Exception ex) { errors.Enqueue(ex); } }, null);
        async Task Wait(Func<bool> predicate, string label)
        {
            var deadline = DateTime.UtcNow.AddSeconds(35);
            while (!predicate()) { if (errors.TryDequeue(out var error)) throw error; if (DateTime.UtcNow > deadline) throw new TimeoutException(label); await Task.Delay(50); }
        }
        static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
        static Task Call(object target, string name, params object?[] args) => (Task)Invoke(target, name, args)!;
        static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
        static T Get<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
        static bool Has(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target) is not null;
        static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }
    private static void Require(bool condition, string label) { if (!condition) throw new Exception(label); }
    private sealed class Profiles : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "VoiceconChecks-" + Guid.NewGuid().ToString("N"));
        public string First => Path.Combine(root, "a");
        public string Second => Path.Combine(root, "b");
        public ContactBook A { get; }
        public ContactBook B { get; }
        public Profiles() { A = new ContactBook(First); B = new ContactBook(Second); }
        public void Dispose()
        {
            A.Dispose(); B.Dispose();
            var path = Path.GetFullPath(root); var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (path.StartsWith(temp + "VoiceconChecks-", StringComparison.OrdinalIgnoreCase) && Directory.Exists(path)) Directory.Delete(path, true);
        }
    }
}
