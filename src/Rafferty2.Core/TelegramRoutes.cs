using System.Collections.Concurrent;
using System.Net;

namespace Rafferty2.Core;

/// <summary>
/// Finds a working way to a data center. Providers close Telegram by address and not all at once, so
/// several official addresses are tried, each started a moment after the one before it, and the one
/// that works is remembered.
/// </summary>
internal sealed class TelegramRoutes
{
    internal delegate Task<TelegramLink> Opener(TelegramWay way, TelegramFraming framing, short dc, CancellationToken token);

    /// <summary>
    /// Telegram's own web addresses. Each serves only the data centers listed with it: others answer
    /// too, but then refuse the key exchange.
    /// </summary>
    private static readonly (int[] Centers, string[] Addresses)[] Web =
    [
        ([2, 4], ["149.154.167.220", "149.154.167.99", "149.154.166.110", "95.161.64.99"]),
        ([1, 3], ["149.154.174.100", "149.154.174.200"]),
        ([5], ["149.154.170.100", "149.154.170.200"]),
    ];

    /// <summary>The data centers themselves; 203 keeps popular files and has no web address.</summary>
    private static readonly Dictionary<int, string> Centers = new()
    {
        [1] = "149.154.175.50", [2] = "149.154.167.51", [3] = "149.154.175.100",
        [4] = "149.154.167.91", [5] = "149.154.171.5", [203] = "91.105.192.100",
    };

    public static TelegramRoutes Shared { get; } = new();

    private static readonly TimeSpan BadFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RestFor = TimeSpan.FromSeconds(3);
    private const int LongestRest = 16;

    private readonly Opener _open;
    private readonly TimeSpan _stagger;
    private readonly ConcurrentDictionary<IPAddress, DateTimeOffset> _bad = new();
    private readonly ConcurrentDictionary<int, IPAddress> _good = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _resting = new();
    private readonly ConcurrentDictionary<int, int> _failures = new();

    public TelegramRoutes(Opener? open = null, TimeSpan? stagger = null)
    {
        _open = open ?? TelegramLink.OpenAsync;
        _stagger = stagger ?? TimeSpan.FromMilliseconds(600);
    }

    /// <summary>Every way to a data center, the most promising first. Negative numbers are the same centers, for media.</summary>
    internal IReadOnlyList<TelegramWay> Ways(short dc)
    {
        var test = Math.Abs((int)dc) > TelegramCipher.TestOffset;
        var id = Math.Abs((int)dc) % TelegramCipher.TestOffset;
        var host = $"kws{id}{(dc < 0 ? "-1" : "")}.web.telegram.org";
        var ways = Web.Where(w => w.Centers.Contains(id)).SelectMany(w => w.Addresses)
            .Select(a => new TelegramWay(host, IPAddress.Parse(a))).ToList();
        if (!test && Centers.TryGetValue(id, out var center)) ways.Add(new(null, IPAddress.Parse(center)));
        var now = DateTimeOffset.UtcNow;
        var good = _good.GetValueOrDefault(id);
        return ways.OrderBy(w => _bad.TryGetValue(w.Address, out var until) && until > now)
            .ThenByDescending(w => w.Address.Equals(good)).ToArray();
    }

    /// <summary>Opens a connection, or throws what stopped the first way when none works.</summary>
    public async Task<TelegramLink> ConnectAsync(TelegramFraming framing, short dc, TimeSpan timeout, CancellationToken token)
    {
        var id = Math.Abs((int)dc) % TelegramCipher.TestOffset;
        // The app asks again and again; with every way closed there is no point in knocking each time.
        if (_resting.TryGetValue(id, out var until) && until > DateTimeOffset.UtcNow)
            throw new IOException(L.T($"Дата-центр {id} пока недоступен.", $"Data center {id} is unavailable for now."));
        var ways = new Queue<TelegramWay>(Ways(dc));
        if (ways.Count == 0) throw new IOException(L.T($"Неизвестный дата-центр {dc}.", $"Unknown data center {dc}."));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        var running = new Dictionary<Task<TelegramLink>, TelegramWay>();
        Exception? problem = null;
        try
        {
            while (ways.Count > 0 || running.Count > 0)
            {
                if (ways.TryDequeue(out var way)) running.Add(_open(way, framing, dc, cts.Token), way);
                var any = Task.WhenAny(running.Keys);
                if (ways.Count > 0) await Task.WhenAny(any, Task.Delay(_stagger, cts.Token)).ConfigureAwait(false);
                else await any.ConfigureAwait(false);
                foreach (var done in running.Keys.Where(t => t.IsCompleted).ToArray())
                {
                    var tried = running[done];
                    if (done.IsCompletedSuccessfully)
                    {
                        running.Remove(done);
                        _good[id] = tried.Address;
                        _failures.TryRemove(id, out _);
                        _bad.TryRemove(tried.Address, out _);
                        return done.Result;
                    }
                    running.Remove(done);
                    if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
                    MarkBad(tried);
                    problem ??= done.Exception?.InnerException ?? new TimeoutException(L.T($"{tried}: нет ответа.", $"{tried}: no reply."));
                }
            }
            // Three seconds, then six, and so on up to a minute.
            var failures = _failures.AddOrUpdate(id, 1, (_, n) => n + 1);
            _resting[id] = DateTimeOffset.UtcNow + RestFor * Math.Min(LongestRest, 1 << Math.Min(failures - 1, 8));
            throw problem ?? new TimeoutException(L.T("Нет ответа.", "No reply."));
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            // Slower ways may still open after the winner.
            foreach (var late in running.Keys)
                _ = late.ContinueWith(async t =>
                {
                    if (t.IsCompletedSuccessfully) await t.Result.DisposeAsync().ConfigureAwait(false);
                    else _ = t.Exception;
                }, TaskScheduler.Default);
        }
    }

    /// <summary>An address that opened but then said nothing goes to the end of the queue for a while.</summary>
    public void MarkBad(TelegramWay way) => _bad[way.Address] = DateTimeOffset.UtcNow + BadFor;

    /// <summary>On another network other addresses may work.</summary>
    public void Forget()
    {
        _bad.Clear();
        _good.Clear();
        _resting.Clear();
        _failures.Clear();
    }
}
