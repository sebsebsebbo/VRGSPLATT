// VRGSPLATT: TRAINING tab › WI-FI. Copies captures from a headset running VRGSPLATT's SEND TO COMPUTER screen
// over the local network: no developer mode, no USB, no adb. The headset is the server (see the Quest app's
// VRGSplattLink.cs), so this app only makes outgoing connections and needs no firewall exception.
//   find   UDP broadcast "VRGSPLATT?" to port 47861 (or GET http://<address>/hello for an address typed in)
//   copy   GET /captures, then GET /tar/<session> for each capture not on this computer yet; needs X-VRG-Code
using System.Formats.Tar;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace VRGSplattWindows;

sealed partial class MainForm
{
    const int WifiHttpPort = 47860, WifiDiscoveryPort = 47861;
    CancellationTokenSource? wifiCts;
    bool Busy => job is { HasExited: false } || wifiCts != null;

    sealed record WifiHeadset(string name, string host, int port);

    // ------------------------------------------------------------------ find
    async void WifiFind(string? address)
    {
        try
        {
            var found = string.IsNullOrWhiteSpace(address) ? await WifiDiscover() : await WifiHello(address.Trim());
            Post(new { type = "wifiFound", headsets = found, typed = !string.IsNullOrWhiteSpace(address) });
        }
        catch (Exception ex)
        {
            Post(new { type = "wifiFound", headsets = Array.Empty<WifiHeadset>(), typed = !string.IsNullOrWhiteSpace(address), error = ex.Message });
        }
    }

    /// Broadcasts on every IPv4 network this computer is on and collects the answers for 1.5 s.
    static async Task<List<WifiHeadset>> WifiDiscover()
    {
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes(); var mask = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                targets.Add(new IPAddress(b));
            }
        }
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        var ask = Encoding.ASCII.GetBytes("VRGSPLATT?1");
        var found = new Dictionary<string, WifiHeadset>();
        using var cts = new CancellationTokenSource(1500);
        var listen = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    if (ParseHello(Encoding.UTF8.GetString(r.Buffer), r.RemoteEndPoint.Address.ToString()) is { } h)
                        lock (found) found[h.host] = h;
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        });
        for (int round = 0; round < 3 && !cts.IsCancellationRequested; round++)   // Wi-Fi drops the odd broadcast
        {
            foreach (var t in targets)
                try { await udp.SendAsync(ask, ask.Length, new IPEndPoint(t, WifiDiscoveryPort)); } catch { }
            try { await Task.Delay(350, cts.Token); } catch (OperationCanceledException) { }
        }
        await listen;
        lock (found) return found.Values.OrderBy(h => h.name).ToList();
    }

    /// For an address typed in by hand ("192.168.1.23" or "192.168.1.23:47861").
    static async Task<List<WifiHeadset>> WifiHello(string address)
    {
        var host = address; int port = WifiHttpPort;
        int c = address.LastIndexOf(':');
        if (c > 0 && int.TryParse(address[(c + 1)..], out var p)) { host = address[..c]; port = p; }
        if (!IPAddress.TryParse(host, out _)) throw new Exception($"\"{address}\" is not an address like 192.168.1.23");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        string text;
        try { text = await http.GetStringAsync($"http://{host}:{port}/hello"); }
        catch (Exception) { throw new Exception($"No answer from {address}. Is SEND TO COMPUTER open in the headset, on the same Wi-Fi?"); }
        return ParseHello(text, host) is { } h ? new List<WifiHeadset> { h } : throw new Exception($"{address} is not a VRGSPLATT headset.");
    }

    static WifiHeadset? ParseHello(string json, string host)
    {
        try
        {
            var n = JsonNode.Parse(json);
            if (n?["app"]?.GetValue<string>() != "VRGSPLATT") return null;
            var name = DeviceLabel(n["name"]?.GetValue<string>() ?? "") is { Length: > 0 } l ? l : "HEADSET";
            return new WifiHeadset(name, host, n["port"]?.GetValue<int>() ?? WifiHttpPort);
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ copy
    async void WifiPull(string host, int port, string code, string name)
    {
        if (Busy) { Post(new { type = "error", message = "A job is already running." }); return; }
        var caps = CapturesDir();
        try { Directory.CreateDirectory(caps); }
        catch (Exception e) { Post(new { type = "error", message = $"Can't use the captures folder {caps}: {e.Message}. Pick another with CAPTURES FOLDER." }); return; }
        var cts = wifiCts = new CancellationTokenSource();
        var jobTitle = $"Wi-Fi from {name}";
        var started = DateTime.Now;
        Post(new { type = "jobStarted", name = jobTitle });
        void Log(string s) => BeginInvoke(() => Post(new { type = "jobLine", line = s }));

        long total = 0, done = 0; int step = 0, steps = 1; string stage = "CONNECTING";
        var timer = new System.Windows.Forms.Timer { Interval = 500 };
        timer.Tick += (_, _) =>
        {
            double el = (DateTime.Now - started).TotalSeconds, d = Interlocked.Read(ref done);
            double rate = el > 1 ? d / el : 0, left = rate > 0 ? (total - d) / rate : 0;
            Post(new { type = "jobProgress", pct = total > 0 ? Math.Clamp(d / total, 0, 0.99) : 0, elapsed = el, left = Math.Max(left, 0),
                       stage, detail = total > 0 ? $"{FmtSize((long)d)} OF {FmtSize(total)}  ·  {FmtSize((long)rate)}/S" : "", step = Math.Max(step, 1), steps });
        };
        timer.Start();

        bool ok = false; string message;
        string? partial = null;
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"http://{host}:{port}/") };
            http.DefaultRequestHeaders.Add("X-VRG-Code", code.Trim());
            Log($"Connecting to {name} at {host}:{port}");
            using (var probe = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(probe.Token, cts.Token))
            {
                var res = await http.GetAsync("captures", linked.Token);
                if (res.StatusCode == HttpStatusCode.Forbidden) throw new Exception("Wrong code. Type the 4 digits shown in the headset (5 wrong tries make a new code).");
                res.EnsureSuccessStatusCode();
                var list = JsonNode.Parse(await res.Content.ReadAsStringAsync(linked.Token))!.AsArray();
                var todo = list.Select(x => (name: x!["name"]!.GetValue<string>(), bytes: x["bytes"]!.GetValue<long>(), mode: x["mode"]?.GetValue<string>() ?? "scan"))
                    .Where(x => SafeSession(x.name) && !File.Exists(Path.Combine(caps, x.name, "session.json"))).ToList();
                Log($"{list.Count} capture{(list.Count == 1 ? "" : "s")} on the headset, {todo.Count} new");
                total = todo.Sum(x => x.bytes);
                steps = Math.Max(todo.Count, 1);
                int copied = 0;
                foreach (var t in todo)
                {
                    step++; stage = $"COPYING {t.name}";
                    Log($"==> {t.name}  ({(t.mode == "4d" ? "4D" : "SCAN")}, {FmtSize(t.bytes)})");
                    var t0 = DateTime.Now;
                    partial = Path.Combine(caps, t.name + ".part");
                    if (Directory.Exists(partial)) Directory.Delete(partial, true);
                    Directory.CreateDirectory(partial);
                    using (var tar = await http.GetAsync("tar/" + Uri.EscapeDataString(t.name), HttpCompletionOption.ResponseHeadersRead, cts.Token))
                    {
                        tar.EnsureSuccessStatusCode();
                        await using var net = await tar.Content.ReadAsStreamAsync(cts.Token);
                        await ExtractTar(net, partial, n => Interlocked.Add(ref done, n), cts.Token);
                    }
                    var final = Path.Combine(caps, t.name);
                    if (Directory.Exists(final)) Directory.Delete(final, true);   // an earlier copy without session.json
                    Directory.Move(partial, final);
                    partial = null;
                    copied++;
                    var secs = Math.Max((DateTime.Now - t0).TotalSeconds, 0.1);
                    Log($"    done in {secs:F0} s ({FmtSize((long)(t.bytes / secs))}/s)");
                }
                ok = true;
                message = todo.Count == 0 ? $"Nothing new on {name}: every capture is already on this computer."
                                          : $"Copied {copied} capture{(copied == 1 ? "" : "s")} from {name} over Wi-Fi in {(DateTime.Now - started).TotalMinutes:F0} min";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { message = "Wi-Fi copy cancelled"; }
        catch (HttpRequestException ex) { message = $"Lost the connection to {name}: {ex.Message}. Keep SEND TO COMPUTER open and the headset on, then press WI-FI again (finished captures are kept)."; }
        catch (IOException ex) { message = $"Lost the connection to {name}: {ex.Message}. Keep SEND TO COMPUTER open and the headset on, then press WI-FI again (finished captures are kept)."; }
        catch (Exception ex) { message = ex.Message; }
        finally
        {
            timer.Stop(); timer.Dispose();
            if (partial != null) try { Directory.Delete(partial, true); } catch { }
            wifiCts = null;
        }
        Post(new { type = "jobDone", name = jobTitle, ok, message });
        SendTraining();
    }

    /// Writes the regular files of a tar stream under dir; rejects paths that would land outside it.
    static async Task ExtractTar(Stream src, string dir, Action<long> progress, CancellationToken ct)
    {
        var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        using var counting = new CountingStream(src, progress);
        using var reader = new TarReader(counting);
        TarEntry? e;
        var buf = new byte[1 << 20];
        while ((e = await reader.GetNextEntryAsync(copyData: false, ct)) != null)
        {
            if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            var dest = Path.GetFullPath(Path.Combine(root, e.Name.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("unsafe path in transfer: " + e.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await using var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            if (e.DataStream != null)
            {
                int n;
                while ((n = await e.DataStream.ReadAsync(buf, ct)) > 0) await fs.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
    }

    static bool SafeSession(string n) => n.Length is > 0 and <= 80 && n.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    static string FmtSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):F1} GB" : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):F0} MB" : $"{bytes / 1024.0:F0} KB";

    /// Read-only pass-through that reports how many bytes have been read.
    sealed class CountingStream(Stream inner, Action<long> onRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { int n = inner.Read(buffer, offset, count); if (n > 0) onRead(n); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { int n = await inner.ReadAsync(buffer, ct); if (n > 0) onRead(n); return n; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
