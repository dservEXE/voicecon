using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;

namespace Voicecon;

internal static class SelfTest
{
    public static int Run()
    {
        if (OperatingSystem.IsMacOS())
        {
            var lib = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libVoiceconNative.dylib"));
            foreach (var name in new[] { "profileKey", "microphoneAllowed", "startAudio", "endAudio", "mainScreen", "screenshot", "closeScreen", "openDecoder", "decode", "closeDecoder", "alertUser" })
                NativeLibrary.GetExport(lib, name);
        }
        var packet = H264Packet.Wrap([0,0,0,1,103,10,0,0,1,104,11,0,0,0,1,101,12], 1, 23, new Size(800, 600), true);
        var (sps, pps, frame) = Viewer.ConvertFrame(packet);
        if (sps is not [103,10] || pps is not [104,11] || frame is not [0,0,0,2,101,12]) return 1;
        using var encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        if (encoder.Encode(new short[320].AsSpan(), 320, new byte[1275].AsSpan(), 1275) <= 0) return 1;
        using var host = new CallSession(new Settings(), localOnly: true);
        using var guest = new CallSession(new Settings(), localOnly: true);
        var offer = host.CreateInviteAsync().GetAwaiter().GetResult();
        var answer = guest.AnswerAsync(InviteCode.Decode(offer)).GetAwaiter().GetResult();
        host.AcceptAnswer(InviteCode.Decode(answer));
        if (!SpinWait.SpinUntil(() => host.State == SIPSorcery.Net.RTCPeerConnectionState.connected, 20000)) return 1;
        Console.WriteLine("PASS video framing, Opus and WebRTC loopback");
        return 0;
    }
}
