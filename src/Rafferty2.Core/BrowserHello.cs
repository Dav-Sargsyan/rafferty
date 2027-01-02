using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Rafferty2.Core;

/// <summary>
/// Makes checks look like a modern browser to the provider. Chrome's first message is about 1.8 KB
/// because of its post-quantum key, so it leaves the computer in two packets, and the site name may
/// land in either of them. A short message fits one packet: a technique can pass with it and still
/// fail in the browser.
/// </summary>
public static class BrowserHello
{
    /// <summary>
    /// Extra protocol names that only make the handshake as long as a browser's.
    /// Servers skip names they do not know.
    /// </summary>
    internal static readonly List<SslApplicationProtocol> PaddedProtocols =
        [SslApplicationProtocol.Http11, .. Enumerable.Range(0, 7).Select(i => new SslApplicationProtocol("x-" + new string((char)('a' + i), 198)))];

    /// <summary>
    /// A TLS 1.3 ClientHello of browser size with the site name at the very end, in the second packet.
    /// The large key share uses a reserved group number that every server ignores.
    /// </summary>
    internal static byte[] Build(string host)
    {
        var name = Encoding.ASCII.GetBytes(host);
        var extensions = new List<byte>();
        void Extension(ushort type, byte[] body)
        {
            extensions.AddRange(U16(type));
            extensions.AddRange(U16((ushort)body.Length));
            extensions.AddRange(body);
        }

        Extension(0x000a, [.. U16(6), .. U16(0x001d), .. U16(0x0017), .. U16(0x0018)]);
        Extension(0x000b, [1, 0]);
        Extension(0x000d, [.. U16(16), .. U16(0x0403), .. U16(0x0804), .. U16(0x0401), .. U16(0x0503), .. U16(0x0805), .. U16(0x0501), .. U16(0x0806), .. U16(0x0601)]);
        Extension(0x0010, [.. U16(9), 8, .. "http/1.1"u8]);
        Extension(0x002b, [4, .. U16(0x0304), .. U16(0x0303)]);
        Extension(0x002d, [1, 1]);
        byte[] shares = [.. U16(0x3a3a), .. U16(1216), .. RandomNumberGenerator.GetBytes(1216), .. U16(0x001d), .. U16(32), .. RandomNumberGenerator.GetBytes(32)];
        Extension(0x0033, [.. U16((ushort)shares.Length), .. shares]);
        Extension(0x0015, new byte[220]);
        Extension(0x0000, [.. U16((ushort)(name.Length + 3)), 0, .. U16((ushort)name.Length), .. name]);

        byte[] body =
        [
            .. U16(0x0303), .. RandomNumberGenerator.GetBytes(32),
            32, .. RandomNumberGenerator.GetBytes(32),
            .. U16(14), .. U16(0x1301), .. U16(0x1302), .. U16(0x1303), .. U16(0xc02b), .. U16(0xc02f), .. U16(0xc02c), .. U16(0xc030),
            1, 0,
            .. U16((ushort)extensions.Count), .. extensions,
        ];
        byte[] handshake = [1, 0, .. U16((ushort)body.Length), .. body];
        return [0x16, 0x03, 0x01, .. U16((ushort)handshake.Length), .. handshake];
    }

    /// <summary>Sends the hello and waits for the server's own hello.</summary>
    internal static async Task<ProtocolCheck> CheckAsync(string host, TimeSpan timeout, CancellationToken token)
    {
        var protocol = L.T("Как Chrome", "Like Chrome");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        var connected = false;
        var timer = Stopwatch.StartNew();
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(host, 443, cts.Token).ConfigureAwait(false);
            connected = true;
            await socket.SendAsync(Build(host), cts.Token).ConfigureAwait(false);
            var reply = new byte[6];
            for (var got = 0; got < reply.Length;)
            {
                var read = await socket.ReceiveAsync(reply.AsMemory(got), cts.Token).ConfigureAwait(false);
                if (read == 0) return new(protocol, CheckOutcome.Reset, null, L.T("Соединение сброшено", "The connection was reset"));
                got += read;
            }
            return reply[0] == 0x16 && reply[5] == 2
                ? new(protocol, CheckOutcome.Ok, timer.Elapsed.TotalMilliseconds, null)
                : new(protocol, CheckOutcome.Error, null, L.T("Сервер получил испорченное начало соединения", "The server received a damaged start of the connection"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(protocol, connected ? CheckOutcome.Timeout : CheckOutcome.Unreachable, null, connected ? L.T("Нет ответа: соединение зависло", "No reply: the connection froze") : L.T("Сервер не отвечает по адресу", "The server’s address doesn’t respond"));
        }
        catch (SocketException ex)
        {
            var check = Probe.Classify(protocol, ex);
            return connected || check.Outcome == CheckOutcome.Dns ? check : check with { Outcome = CheckOutcome.Unreachable };
        }
    }

    private static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }
}
