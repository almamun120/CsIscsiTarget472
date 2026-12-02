using System.Net;
using System.Net.Sockets;

namespace CsIscsi;

public sealed class SessionInfo
{
    public int Id;
    public string Remote, Initiator, Target;
    public DateTime Started;
    public long BytesRead, BytesWritten;
    public override string ToString() => $"{Remote} {Initiator} {Target}";
}

public sealed class IscsiServer
{
    public ServerConfig Config { get; }
    public event Action<string> Log;
    public event Action SessionsChanged;

    TcpListener listener;
    volatile bool running;
    int nextId;
    readonly List<Session> sessions = new();
    readonly HashSet<string> busy = new();
    readonly object gate = new();

    public IscsiServer(ServerConfig cfg) { Config = cfg; }

    public bool Running => running;

    public void Info(string msg) => Log?.Invoke($"{DateTime.Now:HH:mm:ss}  {msg}");

    public void Start()
    {
        if (running) return;
        ReadCache.Instance.Configure(Config.ReadCacheEnabled ? Config.ReadCacheMB : 0);
        VhdxDisk.ReplayLog = Config.VhdxReplayLog;
        DiskFactory.Notice = Info;
        var ip = IPAddress.TryParse(Config.BindAddress, out var a) ? a : IPAddress.Any;
        listener = new TcpListener(ip, Config.Port);
        listener.Start(64);
        running = true;
        Info($"Server started on {ip}:{Config.Port}");
        var l = listener;
        new Thread(() => AcceptLoop(l)) { IsBackground = true, Name = "iscsi-accept" }.Start();
    }

    void AcceptLoop(TcpListener l)
    {
        while (running)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); }
            catch { break; }
            c.NoDelay = true;
            c.ReceiveBufferSize = c.SendBufferSize = 1 << 20;
            var s = new Session(this, c, Interlocked.Increment(ref nextId));
            lock (gate) sessions.Add(s);
            new Thread(s.Run) { IsBackground = true, Name = "iscsi-session" }.Start();
            SessionsChanged?.Invoke();
        }
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        try { listener.Stop(); } catch { }
        List<Session> copy;
        lock (gate) copy = sessions.ToList();
        foreach (var s in copy) s.Close();
        Info("Server stopped");
    }

    internal void Remove(Session s)
    {
        lock (gate) sessions.Remove(s);
        SessionsChanged?.Invoke();
    }

    internal void NotifyChanged() => SessionsChanged?.Invoke();

    public List<SessionInfo> Snapshot()
    {
        lock (gate) return sessions.Select(s => s.Info).ToList();
    }

    public void Disconnect(int id)
    {
        Session s;
        lock (gate) s = sessions.FirstOrDefault(x => x.Info.Id == id);
        s?.Close();
    }

    /// <summary>Exclusive access for writable LUNs (direct write / persistent overlay) so two sessions can't corrupt one image.</summary>
    internal bool TryLock(string key)
    {
        lock (gate) return busy.Add(key.ToLowerInvariant());
    }

    internal void Unlock(string key)
    {
        lock (gate) busy.Remove(key.ToLowerInvariant());
    }

    public static string LocalAddresses()
    {
        var l = new List<string>();
        foreach (var a in Dns.GetHostAddresses(Dns.GetHostName()))
            if (a.AddressFamily == AddressFamily.InterNetwork) l.Add(a.ToString());
        return string.Join(", ", l);
    }
}
