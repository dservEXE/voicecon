using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace Voicecon;

internal sealed partial class MacWindow
{
    [DllImport("VoiceconNative")] private static extern IntPtr mainScreen();
    [DllImport("VoiceconNative")] private static extern int screenshot(IntPtr handle, [Out] byte[] frame);
    [DllImport("VoiceconNative")] private static extern void closeScreen(IntPtr handle);
    private CancellationTokenSource? sharing;
    private int sequence;
    private volatile Viewer? viewer;

    private async Task ToggleShare()
    {
        if (sharing != null) { StopShare(); return; }
        if (room is not { ConnectedCount: > 0 } current) return;
        var prompt = new Window { Title = "Демонстрация экрана", Width = 480, Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = Column();
        body.Margin = new Avalonia.Thickness(18);
        body.Children.Add(Label("Участники смогут увидеть весь основной экран, включая меню и уведомления. Звук системы не передаётся."));
        var actions = Row();
        actions.Children.Add(Button("Показать основной экран", () => prompt.Close(true), "#5550C9"));
        actions.Children.Add(Button("Отмена", () => prompt.Close(false)));
        body.Children.Add(actions); prompt.Content = body;
        if (!await prompt.ShowDialog<bool>(this) || current != room || sharing != null) return;
        using var session = sharing = new CancellationTokenSource();
        UpdateCall();
        var handle = IntPtr.Zero;
        try
        {
            handle = await Task.Run(mainScreen);
            if (session.IsCancellationRequested || current != room) return;
            if (handle == IntPtr.Zero) throw new IOException("Разрешите запись экрана в настройках конфиденциальности macOS и перезапустите Voicecon.");
            current.AnnounceStream(1, 1280, 720, 10);
            status.Text = "Идёт показ основного экрана";
            await Task.Run(async () =>
            {
                var frame = new byte[47000];
                while (!session.IsCancellationRequested)
                {
                    if (current.WantsVideo(1))
                    {
                        var count = screenshot(handle, frame);
                        if (count < 0) throw new IOException("Захват экрана прерван.");
                        if (count > 0 && !session.IsCancellationRequested)
                        {
                            var packet = new byte[5 + count]; packet[0] = 1;
                            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1), (uint)Interlocked.Increment(ref sequence));
                            frame.AsSpan(0, count).CopyTo(packet.AsSpan(5));
                            current.SendVideo(packet);
                        }
                    }
                    await Task.Delay(100);
                }
            });
        }
        finally
        {
            if (handle != IntPtr.Zero) closeScreen(handle);
            if (sharing == session) StopShare();
        }
    }
    private void StopShare()
    {
        if (sharing == null) return;
        sharing.Cancel(); sharing = null;
        if (room?.IsStreaming(1) == true) room.StopVideo(1, (uint)Interlocked.Increment(ref sequence));
        status.Text = "Демонстрация завершена"; UpdateCall();
    }
    private void UpdateStreams()
    {
        streams.Children.Clear();
        var available = room?.RemoteStreams ?? [];
        if (viewer is { } v && !available.Any(s => v.Match(s.PeerId, s.Kind))) v.Window.Close();
        foreach (var stream in available)
        {
            var title = stream.Name + (stream.Kind == 1 ? " · экран" : " · камера");
            streams.Children.Add(Button("Смотреть " + title, () =>
            {
                viewer?.Window.Close();
                if (room is not { } current) return;
                var next = viewer = new Viewer(stream.PeerId, stream.Kind, title);
                next.Window.Closed += (_, _) =>
                {
                    if (viewer == next) viewer = null;
                    next.Dispose();
                    if (room == current && !current.IsDisposed) current.Watch(stream.PeerId, stream.Kind, false);
                };
                next.Window.Show();
                current.Watch(stream.PeerId, stream.Kind, true);
            }));
        }
    }
    private void StopMedia()
    {
        StopShare(); viewer?.Window.Close(); streams.Children.Clear();
    }
    private void ReceiveFrame(string id, string name, byte[] packet)
    {
        if (packet.Length < 6 || viewer is not { } target || !target.Match(id, packet[0])) return;
        target.Submit(packet, bytes => Post(() => { if (viewer == target) target.Show(bytes); }));
    }
}

internal sealed class Viewer : IDisposable
{
    [DllImport("VoiceconNative")] private static extern IntPtr openDecoder(byte[] sps, int ns, byte[] pps, int np);
    [DllImport("VoiceconNative")] private static extern void closeDecoder(IntPtr decoder);
    private delegate void Output(IntPtr jpeg, int count);
    [DllImport("VoiceconNative")] private static extern int decode(IntPtr decoder, byte[] frame, int count, Output output);
    private readonly string peer;
    private readonly byte kind;
    private readonly Image image = new();
    public Window Window { get; }
    private IntPtr decoder;
    private readonly object gate = new();
    private bool closed;
    private int pending;
    public Viewer(string peer, byte kind, string title)
    {
        this.peer = peer; this.kind = kind;
        Window = new Window { Title = title, Width = 960, Height = 600, Content = image };
    }
    public bool Match(string id, byte type) => id == peer && type == kind;
    public void Show(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var old = image.Source as Bitmap;
            image.Source = new Bitmap(stream);
            old?.Dispose();
        }
        finally { Interlocked.Exchange(ref pending, 0); }
    }

    // Convert Annex B start codes to the length-prefixed samples expected by VideoToolbox.
    internal static (byte[]? Sps, byte[]? Pps, byte[] Data) ConvertFrame(byte[] packet)
    {
        byte[]? sps = null, pps = null;
        using var output = new MemoryStream();
        int start = -1;
        Span<byte> size = stackalloc byte[4];
        for (int i = H264Packet.Header; i <= packet.Length; i++)
        {
            if (i < packet.Length && (i + 2 >= packet.Length || packet[i] != 0 || packet[i+1] != 0 || packet[i+2] != 1)) continue;
            var end = i;
            if (end > start + 1 && packet[end-1] == 0) end--;
            if (start >= 0 && end > start)
            {
                var data = packet.AsSpan(start, end - start);
                switch (data[0] & 31)
                {
                    case 7: sps = data.ToArray(); break;
                    case 8: pps = data.ToArray(); break;
                    case 1 or 5:
                        BinaryPrimitives.WriteInt32BigEndian(size, data.Length);
                        output.Write(size); output.Write(data); break;
                }
            }
            start = i + 3; i += 2;
        }
        return (sps, pps, output.ToArray());
    }
    public void Submit(byte[] packet, Action<byte[]> display)
    {
        lock (gate)
        {
            if (closed) return;
            if (!H264Packet.Valid(packet))
            {
                if (packet.Length <= 48000 && VideoCodec.ValidJpeg(packet.AsSpan(5)) && Interlocked.Exchange(ref pending, 1) == 0)
                    display(packet[5..]);
                return;
            }
            var (sps, pps, data) = ConvertFrame(packet);
            if (sps != null && pps != null)
            {
                if (decoder != IntPtr.Zero) closeDecoder(decoder);
                decoder = openDecoder(sps, sps.Length, pps, pps.Length);
            }
            if (decoder == IntPtr.Zero || data.Length == 0) return;
            decode(decoder, data, data.Length, (ptr, count) =>
            {
                if (Interlocked.Exchange(ref pending, 1) != 0) return;
                var bytes = new byte[count]; Marshal.Copy(ptr, bytes, 0, count); display(bytes);
            });
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            if (decoder != IntPtr.Zero) closeDecoder(decoder);
            (image.Source as Bitmap)?.Dispose();
        }
    }
}
