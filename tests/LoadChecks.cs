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
        var origins = Enumerable.Range(0,3).Select(_ => Guid.NewGuid()).ToArray();
        var full = new SyncFrame(origins, Enumerable.Range(1,30000).Select(i => ProgressPoint.New(origins[i % 3], i,
            new("Episode", new() { ["Tvdb"] = (9000000+i).ToString(), ["Imdb"] = "tt" + (20000000+i), ["Tmdb"] = (5000000+i).ToString() },
                new() { ["Tvdb"] = (300000+i/20).ToString(), ["Imdb"] = "tt" + (1000000+i/20), ["Tmdb"] = (70000+i/20).ToString() },
                1+i%9, i, 13800000000+i, ""), 0, true, at.AddMinutes(-i), [])).ToArray(), []);
        var clear = JsonSerializer.SerializeToUtf8Bytes(full).Length;
        var asked = a.Request("Read",b.Session,new(Guid.NewGuid(), SyncStore.Secret(), node));
        var reply = b.Reply("Read",b.Session,asked,new(full));
        check(clear > PeerChannel.MaxBody && a.ReadReply("Read",b.Session,asked,reply)?.Frame?.Points.Length == 30000,
            "the longest accepted history fits in one message");
        check(b.Accept("Read",b.Session,a.Request("Read",b.Session,new(Guid.NewGuid(), new string('x', 70000), node))) == null,
            "a small message cannot expand without limit");
        Console.WriteLine($"Load: 30000 events, {clear} bytes, {reply.Data.Length} after compression");
        Console.WriteLine($"Load: {count} events, {wire.Length} encrypted bytes, {watch.ElapsedMilliseconds} ms");
    }
}
