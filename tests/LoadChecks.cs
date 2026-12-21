using System.Diagnostics;
using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Sync;

internal static class LoadChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const int count = 10000;
        var watch = Stopwatch.StartNew();
        var node = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var points = Enumerable.Range(1,count).Select(i => ProgressPoint.New(node,i,
            new("Movie",new() { ["Tmdb"] = i.ToString() },null,null,null,60000000000,""),
            10000000000+i, i % 2 == 0, at, [])).ToArray();
        var frame = new SyncFrame([node],points,[],new() { [node] = count });
        var merged = SyncFrame.Join([frame,frame,frame]);
        check(merged.Points.Length == count && merged.Points.All(p => p.Valid()), "ten thousand distinct events after replay");
        var key = SyncStore.Secret();
        var a = new PeerChannel("A",new("B","https://b.test/",key));
        var b = new PeerChannel("B",new("A","https://a.test/",key));
        var packet = a.Request("Plan",b.Session,new(Guid.NewGuid(), SyncStore.Secret(),node,Incoming:merged));
        var wire = JsonSerializer.SerializeToUtf8Bytes(packet);
        check(wire.Length < PeerChannel.MaxEnvelope, "ten thousand events fit encrypted peer transport");
        var incoming = b.Accept("Plan",b.Session,JsonSerializer.Deserialize<PeerPacket>(wire)!)!.Incoming!;
        check(incoming.Stamp() == merged.Stamp() && incoming.Points.All(p => p.Valid()), "encrypted roundtrip");
        check(new LinkRules(Receive:1).Inbound(incoming).Points.Length == count/2, "large selective transfer");
        check(b.Accept("Plan",b.Session,packet) == null, "large replay blocked");
        Console.WriteLine($"Load: {count} events, {wire.Length} encrypted bytes, {watch.ElapsedMilliseconds} ms");
    }
}
