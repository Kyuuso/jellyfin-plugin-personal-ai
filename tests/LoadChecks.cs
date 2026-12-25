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
        // A linked server that sends as much as it can.
        full = full with { Revisions = origins.ToDictionary(o => o, _ => 30000L) };
        watch.Restart();
        var (trusted, rejected) = full.Trusted(new() { Node = node }, origins[0], new Dictionary<Guid, long> { [node] = 5, [origins[0]] = 9 });
        check(trusted.Points.Length == 30000 && !rejected, "all of them are accepted");
        Console.WriteLine($"Load: 30000 events checked in {watch.ElapsedMilliseconds} ms");
        var copies = Enumerable.Range(1, 30000).Select(i => ProgressPoint.New(origins[0], i, points[0].Media, i, false, at, [])).ToArray();
        var many = new SyncFrame(origins, copies, [], origins.ToDictionary(o => o, _ => 30000L));
        check(!SyncFrame.Valid(many) && SyncFrame.Valid(many with { Points = copies[..SyncFrame.MaxCopies] })
            && many.Trusted(new() { Node = node }, origins[0], new Dictionary<Guid, long>()) is { Rejected: true, Frame.Points.Length: SyncFrame.MaxCopies },
            "not all of them can be about the same title, which would take minutes to compare");
        var parts = new PreviewParts();
        var walk = Guid.NewGuid();
        SyncFrame Part(int n) => full with { Points = full.Points.Select(p => p with { Id = new Guid(n, 0, 0, p.Id.ToByteArray()[8..]), Origin = origins[n % 3] }).ToArray() };
        parts.Add(walk, node, Part(1));
        check(parts.Add(walk, node, Part(2)).Points.Length == 60000 && parts.Add(walk, node, Part(1)).Points.Length == 60000, "both sides of a new link by several routes");
        var refused = false;
        try { parts.Add(walk, node, Part(3)); } catch (InvalidOperationException) { refused = true; }
        check(refused && parts.Add(walk, node, Part(2)).Points.Length == 60000, "but no more than that");
        Console.WriteLine($"Load: 30000 events, {clear} bytes, {reply.Data.Length} after compression");
        Console.WriteLine($"Load: {count} events, {wire.Length} encrypted bytes, {watch.ElapsedMilliseconds} ms");
    }
}
