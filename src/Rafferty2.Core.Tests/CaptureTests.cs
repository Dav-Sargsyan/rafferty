using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

/// <summary>Asks the packet driver's own library which packets a filter takes. No driver is started.</summary>
public sealed partial class CaptureTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();

    [LibraryImport("WinDivert.dll", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinDivertHelperCompileFilter(string filter, int layer, nint compiled, uint length, out nint error, out uint position);

    [LibraryImport("WinDivert.dll", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinDivertHelperEvalFilter(string filter, byte[] packet, uint length, byte[] address);

    static CaptureTests() => NativeLibrary.SetDllImportResolver(typeof(CaptureTests).Assembly, (name, _, _) =>
        name == "WinDivert.dll" ? NativeLibrary.Load(Path.Combine(RuntimeFolder(), "bin", name)) : 0);

    private static string RuntimeFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(folder.FullName, "runtime", "bin"))) folder = folder.Parent!;
        return Path.Combine(folder.FullName, "runtime");
    }

    private static bool Takes(string filter, int port, byte[] payload, bool outbound = true, bool v6 = false)
    {
        var header = v6 ? 40 : 20;
        var packet = new byte[header + 8 + payload.Length];
        if (v6)
        {
            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(8 + payload.Length));
            packet[6] = 17;
            packet[7] = 64;
        }
        else
        {
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
            packet[8] = 64;
            packet[9] = 17;
        }
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header), 51234);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header + 2), (ushort)port);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header + 4), (ushort)(8 + payload.Length));
        payload.CopyTo(packet, header + 8);
        var address = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(address.AsSpan(8), (outbound ? 1u << 17 : 0) | (v6 ? 1u << 20 : 0));
        return WinDivertHelperEvalFilter(filter, packet, (uint)packet.Length, address);
    }

    private static byte[] Payload(int length, params byte[] start)
    {
        var data = new byte[length];
        start.CopyTo(data, 0);
        return data;
    }

    private static readonly byte[] Discovery = Payload(74, 0, 1, 0, 0x46, 1, 2, 3, 4);
    private static readonly byte[] Stun = Payload(28, 0, 1, 0, 8, 0x21, 0x12, 0xA4, 0x42);
    private static readonly byte[] Sound = Payload(160, 0x90, 0x78, 1, 2, 3, 4);
    private static readonly byte[] Screen = Payload(1200, 0x90, 0x65, 1, 2, 3, 4);
    private static readonly byte[] Receipts = Payload(60, 0x81, 0xC9, 0, 7);

    [Fact]
    public void FiltersAreValidForEveryVoiceAlt()
    {
        foreach (var filter in Library.VoiceTechniques.Select(CommandBuilder.VoiceCapture).Append(CommandBuilder.QuicCapture))
            Assert.True(WinDivertHelperCompileFilter(filter, 0, 0, 0, out var error, out var position), $"{filter}: {Marshal.PtrToStringUTF8(error)} at {position}");
    }

    [Fact]
    public void OnlyServicePacketsOfDiscordAreTaken()
    {
        foreach (var voice in Library.VoiceTechniques)
        {
            var filter = CommandBuilder.VoiceCapture(voice);
            foreach (var v6 in new[] { false, true })
            {
                foreach (var port in new[] { 19294, 50001, 50100 })
                {
                    Assert.True(Takes(filter, port, Discovery, v6: v6), voice.Id);
                    Assert.True(Takes(filter, port, Stun, v6: v6), voice.Id);
                    Assert.False(Takes(filter, port, Sound, v6: v6), voice.Id);
                    Assert.False(Takes(filter, port, Screen, v6: v6), voice.Id);
                    Assert.False(Takes(filter, port, Receipts, v6: v6), voice.Id);
                    Assert.False(Takes(filter, port, Discovery, outbound: false, v6: v6), voice.Id);
                }
                Assert.False(Takes(filter, 27015, Discovery, v6: v6), voice.Id);
            }
            Assert.Equal(voice.Range is not null, Takes(filter, 50050, Payload(80, 0x17, 1, 2)));
        }
    }

    [Fact]
    public void OnlyTheStartOfAQuicConnectionIsTaken()
    {
        Assert.True(Takes(CommandBuilder.QuicCapture, 443, Payload(1250, 0xC3, 0, 0, 0, 1)));
        Assert.True(Takes(CommandBuilder.QuicCapture, 443, Payload(1230, 0xCF, 0, 0, 0, 1), v6: true));
        Assert.False(Takes(CommandBuilder.QuicCapture, 443, Payload(1250, 0x4B, 1, 2, 3)));
        Assert.False(Takes(CommandBuilder.QuicCapture, 443, Payload(40, 0xC3)));
        Assert.False(Takes(CommandBuilder.QuicCapture, 27015, Payload(1250, 0xC3)));
        Assert.False(Takes(CommandBuilder.QuicCapture, 443, Payload(1250, 0xC3), outbound: false));
    }
}
