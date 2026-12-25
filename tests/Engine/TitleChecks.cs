using Jellyfin.Plugin.PersonalAI.Sync;
using MediaBrowser.Model.Entities;

// Titles with several files and episodes, on servers that do not have the same ones.
internal static class TitleChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        await Libraries(check);
        await Hidden(check);
        await Standing(check);
        await Replaced(check);
        await Imported(check);
        await Shown(check);
        await Watched(check);
        await Cuts(check);
        await Older(check);
        await Episodes(check);
        await Services(check);
        await Excluded(check);
        await Moved(check);
        await Early(check);
        await Grouped(check);
        await Nameless(check);
        await Corrected(check);
        await Chapters(check);
        Remembered(check);
        await Chosen(check);
    }

    private static string Files(Site site, params int[] files) => string.Join(" ", files.Select(site.Show).Select(s => s[(s.IndexOf('=') + 1)..]));

    // A is linked to B, and both have the first film.
    private static async Task<(Network Net, Site A, Site B)> Two(int films = 1)
    {
        var net = new Network(films, "A", "B");
        await net.Link(net.Sites["A"], net.Sites["B"], new(Services: 7, Clears: true), new(Services: 7, Clears: true));
        return (net, net.Sites["A"], net.Sites["B"]);
    }

    // The file that had the last event of a title is not the one that stands for it now.
    private static async Task Replaced(Action<bool, string> check)
    {
        foreach (var how in new[] { "replaced", "deleted", "hidden", "improved", "played in the version that is deleted" })
            foreach (var by in how.StartsWith("played") ? ["A"] : new[] { "A", "B" })
                foreach (var left in new[] { 0, 30 })
                {
                    var what = $"{how}, {by} played 70, {left} in the file that is left";
                    var (net, a, b) = await Two();
                    using var _ = net;
                    b.Play(1, 20);
                    await net.Poll();
                    var played = how.StartsWith("played") ? a.Version(1) : 1;
                    var other = how == "replaced" || played != 1 ? 1 : a.Version(1, kids: how == "hidden");
                    net.Sites[by].Play(played, 70);
                    await net.Poll();
                    // The better file stands for the title some time before the old one is deleted.
                    if (how == "improved")
                    {
                        a.Join(other, null);
                        a.Join(1, other);
                        await net.Poll();
                        check(Files(a, other) == "70", "the title still shows its other version");
                    }
                    b.Online = false;
                    if (how == "improved") a.Join(1, null);
                    if (how == "deleted" || played != 1) a.Lose(played);
                    else a.Delete(1, hide: how == "hidden");
                    if (how == "replaced") a.Again(1);
                    a.Quiet(other, false, left, left > 0 ? DateTime.UtcNow.AddDays(-9) : null);
                    await net.Poll();
                    a.Rate(other, 8);
                    b.Online = true;
                    await net.Poll();
                    check(a.Account.Local.Count == (by == "A" ? 1 : 0), $"it is still an event of {by}, {what}");
                    check(b.Show(1) == "B=70", $"rating it takes nothing from the others, {what}: {b.Show(1)}");
                    check(Files(a, other) == (by == "B" ? "70" : $"{left}"), $"what others played is written there again, {what}: {Files(a, other)}");
                    check(a.Account.Files.Count == (by == "B" ? 0 : 1), $"and then this file has it, {what}");
                    b.Play(1, 75);
                    await net.Poll();
                    check(Files(a, other) == "75", $"B goes on, {what}: {Files(a, other)}");
                    b.Online = false;
                    a.Play(other, 80);
                    await net.Poll();
                    b.Online = true;
                    await net.Poll();
                    check(b.Show(1) == "B=80" && !a.Asks(other), $"A goes on, {what}: {b.Show(1)}");
                }
        // Before the first poll after the change, and with the other server off.
        foreach (var online in new[] { false, true })
            foreach (var next in new[] { 60, -1 })
            {
                var (net, a, b) = await Two();
                using var _ = net;
                b.Play(1, 40);
                await net.Poll();
                a.Delete(1);
                a.Again(1);
                b.Online = online;
                if (!online) await net.Poll();
                a.Play(1, next);
                await net.Poll();
                b.Online = true;
                await net.Poll();
                check(net.Row(1) == (next < 0 ? "A=seen B=seen" : "A=60 B=60"), $"a replaced file goes on from what B played, online {online}: {net.Row(1)}");
            }
        // The user rates the new file, or starts it, before the first poll.
        foreach (var start in new[] { false, true })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            a.Delete(1);
            a.Again(1);
            a.Quiet(1, false, 7, DateTime.UtcNow.AddDays(-9));
            if (start) a.Begin(1); else a.Rate(1, 8);
            await net.Poll();
            check(net.Row(1) == "A=40 B=40", $"an old position in the new file is not taken for a new title, start {start}: {net.Row(1)}");
        }
        // It starts and stops at once in the new file, or in the one that has what others played.
        foreach (var old in new[] { false, true })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            var next = old ? a.Version(1) : 1;
            if (old) { a.Join(next, null); a.Join(1, next); await net.Poll(); }
            b.Online = false;
            if (!old) { a.Delete(1); a.Again(1); await net.Poll(); }
            a.Play(1, 0);
            b.Online = true;
            await net.Poll();
            check(Files(a, next) == (old ? "0" : "40") && b.Show(1) == "B=40", $"only a title that was started again is left as it is, old file {old}: {Files(a, next)} {b.Show(1)}");
        }
        // The version that has what B played changes, and nobody records it.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            var next = a.Version(1);
            a.Join(next, null);
            a.Join(1, next);
            await net.Poll();
            a.Quiet(1, false, 30, a.Date(1)!.Value.AddMinutes(-1));
            await net.Poll();
            check(Files(a, next) == "30", "what was not recorded in the file that was played is left as it is: " + Files(a, next));
        }
        // Nothing is written in a file that is playing, and there is nothing to ask either.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            a.Delete(1);
            a.Again(1);
            a.Watching = a.Films[0].Id;
            await net.Poll();
            check(net.Row(1) == "A=0 B=40", "a replaced file that is playing waits: " + net.Row(1));
            a.Watching = null;
            await net.Poll();
            check(net.Row(1) == "A=40 B=40", "and then it gets what others played: " + net.Row(1));
        }
        // Its identification is corrected afterwards, and B has progress of the other film.
        foreach (var version in new[] { false, true })
            foreach (var left in new[] { 0, 30 })
            {
                var (net, a, b) = await Two(2);
                using var _ = net;
                a.Delete(2);
                var file = version ? a.Version(1) : 1;
                a.Play(file, 30);
                await net.Poll();
                if (version) a.Lose(file); else { a.Delete(1); a.Again(1); }
                if (left > 0) a.Quiet(1, false, left, DateTime.UtcNow.AddDays(-9));
                await net.Poll();
                a.Number(1, "Tmdb", "102");
                b.Play(2, 50);
                await net.Poll();
                check(Files(a, 1) == (left > 0 ? "30?" : "50"), $"another title gets its own progress, version {version}, {left} in the file: {Files(a, 1)}");
            }
        // The main file of both servers is a longer one now, and the known event is about the other cut.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            a.Play(other, 30);
            await net.Poll();
            foreach (var site in new[] { a, b }) site.Films[0].RunTimeTicks = TimeSpan.FromMinutes(200).Ticks;
            b.Play(1, 50);
            await net.Poll();
            check(a.Show(1) == "A=50", "another cut gets its own progress: " + a.Show(1));
        }
        // The account is linked with another server after that.
        foreach (var minutes in new[] { 40, -1 })
            foreach (var service in new[] { false, true })
            {
                using var net = new Network(2, "A", "B", "C");
                var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
                if (service) a.Connect(false); else await net.Link(a, b, new(Clears: true), new(Clears: true));
                a.Quiet(2, false, 20, DateTime.UtcNow.AddDays(-30));
                a.Play(2, 25);
                a.Bring(2, DateTime.UtcNow.AddDays(-20));
                a.Play(1, minutes);
                await a.Poll();
                a.Delete(1);
                a.Again(1);
                await a.Poll();
                await net.Link(a, c, new(Clears: true), new(Clears: true), "Merge");
                await net.Poll();
                check(c.Show(1) == (minutes < 0 ? "C=seen" : "C=40"), $"a new link gets what was played in the old file, {minutes}, service {service}: {c.Show(1)}");
            }
        // The servers of the others were linked again, and offer the same with other events.
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            await net.Link(b, c, new(Clears: true), new(Clears: true));
            a.Play(1, 21);
            await net.Poll(3);
            await b.Engine.Disconnect(b.User.Id, b.Account.Links.Single(l => l.Peer == "A").Id, default);
            await net.Poll(3);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            await net.Poll(3);
            c.Delete(1);
            c.Again(1);
            await net.Poll(3);
            check(c.Show(1) == "C=21", "what others played is written again although they were linked again: " + c.Show(1));
        }
        // It was played in another version before the link, or the user kept it. Then that version is deleted.
        foreach (var kept in new[] { false, true })
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var other = a.Version(1);
            a.Quiet(other, false, 40, DateTime.UtcNow.AddDays(-3));
            await net.Link(a, b, new(Clears: true), new(Clears: true), kept ? "Future" : "Merge");
            if (kept)
            {
                b.Play(1, 20);
                await net.Poll();
                var asked = a.Account.Conflicts.Single();
                await a.Engine.Resolve(a.User, asked.Item, Guid.Empty, asked.Version, default);
            }
            await net.Poll();
            a.Lose(other);
            await net.Poll();
            a.Rate(1, 8);
            await net.Poll();
            check(net.Row(1) == (kept ? "A=40 B=20" : "A=0 B=40"), $"rating the file that is left takes nothing, kept {kept}: {net.Row(1)}");
        }
        // The new file was opened, and the server stopped before there was any progress.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            b.Online = false;
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            a.Quiet(1, false, 0, DateTime.UtcNow);
            b.Online = true;
            await net.Poll();
            check(net.Row(1) == "A=40 B=40", "an empty file gets what others played, whatever its date: " + net.Row(1));
        }
        // B still offers what it played before, since it has not read what A played.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 20);
            await net.Poll();
            a.Play(1, 70);
            a.Delete(1);
            a.Again(1);
            await a.Poll();
            await a.Poll();
            check(a.Account.Local.Count == 1, "what was played here stays an event of this server");
            await net.Poll();
            check(b.Show(1) == "B=70", "and it reaches the others: " + net.Row(1));
        }
        // Another plugin brings its own progress to the new file.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 40);
            await net.Poll();
            b.Online = false;
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow.AddDays(-9), 50);
            a.Rate(1, 8);
            b.Online = true;
            await net.Poll();
            check(net.Row(1) == "A=50 B=40", "what an import has brought is not replaced by the known event: " + net.Row(1));
        }
        // The user had kept what there was here.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Quiet(1, false, 40, DateTime.UtcNow);
            b.Play(1, 60);
            await net.Poll();
            var asked = a.Account.Conflicts.Single();
            await a.Engine.Resolve(a.User, asked.Item, Guid.Empty, asked.Version, default);
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            check(net.Row(1) == "A=40 B=60", "what the user kept passes to the new file: " + net.Row(1));
        }
        // An import marked it, and the new file is empty.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Play(1, 30);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow);
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            a.Mark(1, true);
            await net.Poll();
            check(net.Row(1) == "A=seen B=seen", "a mark counts although an import had put it in the file before: " + net.Row(1));
        }
        // It had the identifiers of another film when it was watched.
        foreach (var online in new[] { false, true })
        {
            var (net, a, b) = await Two(2);
            using var _ = net;
            a.Number(1, "Tmdb", "102");
            b.Online = online;
            a.Play(1, -1);
            await net.Poll();
            a.Number(1, "Tmdb", "101");
            await net.Poll();
            a.Delete(1);
            await net.Poll();
            check(!a.Account.Has(a.Films[1].Id) || online, "the other film gets nothing");
            b.Mark(2, false);
            b.Online = true;
            await net.Poll();
            a.Play(2, 30);
            await net.Poll();
            check(b.Show(2) == "B=30", $"what is played in the other film is recorded, online {online}: {b.Show(2)}");
        }
        // A change that was not recorded in the only file of the title is not older for having the date of the playback.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Play(1, 40);
            await net.Poll();
            a.Quiet(1, false, 70, a.Date(1));
            b.Play(1, 50);
            await net.Poll();
            check(a.Asks(1), "what was not recorded is not replaced without asking: " + net.Row(1));
        }
    }

    // An import, or its undo, in a title with several files. It is not activity, and what is known is still shared.
    private static async Task Imported(Action<bool, string> check)
    {
        // A server that is linked later gets what is known.
        async Task Later(Network net, Site a, string expected, string what)
        {
            var c = net.Sites["C"];
            await net.Link(a, c, new(Clears: true), new(Clears: true));
            await net.Poll();
            check(c.Show(1) == "C=" + expected, $"a server that is linked later gets what was played, {what}: {c.Show(1)}");
        }
        foreach (var how in new[] { "replaced", "deleted", "improved" })
            foreach (var by in new[] { "A", "B" })
                foreach (var left in new[] { 0, 7 })
                    foreach (var import in new[] { "watched", "undone", "rating", "rating undone" })
                    {
                        var what = $"{how}, {by} played 70, {left} in the file that is left, {import}";
                        using var net = new Network(1, "A", "B", "C");
                        var (a, b) = (net.Sites["A"], net.Sites["B"]);
                        await net.Link(a, b, new(Clears: true), new(Clears: true));
                        net.Sites[by].Play(1, 70);
                        await net.Poll();
                        var file = how == "replaced" ? 1 : a.Version(1);
                        if (how == "improved") { a.Join(file, null); a.Join(1, file); await net.Poll(); a.Join(1, null); }
                        b.Online = false;
                        if (how == "deleted") a.Lose(1); else a.Delete(1);
                        if (how == "replaced") a.Again(1);
                        a.Quiet(file, false, left, left > 0 ? DateTime.UtcNow.AddDays(-9) : null);
                        await net.Poll();
                        var undo = import.StartsWith("rating") ? a.Import(file, rating: 8) : a.Import(file, played: true);
                        if (import.EndsWith("undone")) undo();
                        check(a.Account.Imported.Count == (import == "watched" ? 1 : 0) && a.Account.Local.Count == (by == "A" ? 1 : 0), "it is no activity, and nothing is left of it, " + what);
                        b.Online = true;
                        await net.Poll();
                        check(b.Show(1) == "B=70" && Files(a, file) == (import == "watched" ? "seen" : by == "B" ? "70" : $"{left}"), $"what others played is written there again, {what}: {Files(a, file)} {b.Show(1)}");
                        if (import == "watched") continue;
                        await Later(net, a, "70", what);
                        b.Play(1, 80);
                        await net.Poll();
                        check(Files(a, file) == "80", $"and what they play next too, {what}: {Files(a, file)}");
                    }
        // Nobody has played it yet, and its file is replaced after the import.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Import(1, played: true);
            a.Delete(1);
            a.Again(1);
            a.Quiet(1, true, 0, DateTime.UtcNow);
            await net.Poll();
            a.Mark(1, false);
            a.Mark(1, true);
            await net.Poll();
            check(a.Account.Imported.Count == 0 && a.Account.Titles.Count == 1 && b.Show(1) == "B=seen", $"what an import had marked is known in the new file: {b.Show(1)}");
        }
        // An agent sees the versions of two libraries apart, and marks one of them.
        foreach (var file in new[] { 1, 2 })
            foreach (var played in new[] { 1, 2 })
            {
                var what = $"import of {file}, played in {played}";
                using var net = new Network(1, "A", "B", "C");
                var (a, b) = (net.Sites["A"], net.Sites["B"]);
                await net.Link(a, b, new(Clears: true), new(Clears: true));
                a.Version(1, kids: true);
                a.Play(played, 70);
                await net.Poll();
                var undo = a.Import(file, played: true);
                check(a.Account.Imported.Single() is var (item, state) && item == a.Films[0].Id && state == -1, "an import is about the title, " + what);
                undo();
                check(a.Account.Imported.Count == 0, "nothing is left of it, " + what);
                await Later(net, a, "70", what);
            }
        // An import removes the mark of a title that was watched in one of its files, or another plugin does.
        foreach (var how in new[] { "one file", "in a version", "improved" })
            foreach (var by in new[] { "A", "B" })
                foreach (var plugin in new[] { false, true })
                    foreach (var then in new[] { "nothing", "rates", "stops at once", "plays" })
                    {
                        var what = $"{how}, {by} had watched it, plugin {plugin}, {then}";
                        var (net, a, b) = await Two();
                        using var _ = net;
                        a.Connect(false);
                        var other = how == "one file" ? 1 : a.Version(1);
                        var main = how == "improved" ? other : 1;
                        // Only this file has the mark.
                        var file = how == "in a version" ? other : 1;
                        net.Sites[by].Play(by == "A" ? file : 1, -1);
                        await net.Poll();
                        if (how != "one file") a.Quiet(file == 1 ? other : 1, false, 0, null);
                        if (how == "improved") { a.Join(main, null); a.Join(1, main); }
                        await net.Poll();
                        if (!plugin) a.Import(main, played: false);
                        else foreach (var f in new[] { file, main }.Distinct()) a.Clear(f);
                        await net.Poll();
                        var views = a.Trakt.Count;
                        if (then == "rates") a.Rate(main, 8);
                        if (then is "stops at once" or "plays") a.Begin(main);
                        if (then == "stops at once") a.Play(main, 0);
                        if (then == "plays") a.Play(main, 40);
                        await net.Poll();
                        check(Files(a, main) == (then == "plays" ? "40" : "0") && b.Show(1) == (then == "plays" ? "B=seen?" : "B=seen"), $"an import that removes the mark counts only here, {what}: {Files(a, main)} {b.Show(1)}");
                        if (then != "plays") continue;
                        a.Play(main, -1);
                        await net.Poll();
                        check(a.Trakt.Skip(views).Count(t => t.Contains("/sync/history")) == 1, $"watching it again is a new view, {what}: {string.Join(" ", a.Trakt.Skip(views))}");
                    }
        // The file that was played last is emptied, so the older progress of another one shows again.
        foreach (var (main, by) in new[] { (false, "A"), (true, "A"), (true, "B") })
            foreach (var how in new[] { "stopped at once", "another plugin" })
                foreach (var then in new[] { "rates", "loses the other one", "links C", "links B again", "imports and undoes" })
                {
                    // What others had played is forgotten with the last link.
                    if (by == "B" && then == "links B again") continue;
                    var what = $"main {main}, {by} had played it, {how}, {then}";
                    using var net = new Network(2, "A", "B", "C");
                    var (a, b) = (net.Sites["A"], net.Sites["B"]);
                    await net.Link(a, b, new(Clears: true), new(Clears: true));
                    a.Connect(false);
                    a.Import(2, played: true);
                    var version = a.Version(1);
                    var (last, first) = main ? (1, version) : (version, 1);
                    a.Play(first, 20);
                    await net.Poll();
                    net.Sites[by].Play(last, 50);
                    await net.Poll();
                    if (how == "another plugin") a.Clear(last);
                    else { a.Begin(last); a.Play(last, 0); }
                    await net.Poll();
                    check(Files(a, 1) == "20", $"and it is not written again, {what}: {Files(a, 1)}");
                    var sent = a.Trakt.Count;
                    if (then == "rates") a.Rate(first, 8);
                    if (then == "loses the other one") { a.Delete(first); a.Rate(last, 8); }
                    if (then == "links C") await Later(net, a, "50", what);
                    if (then == "links B again")
                    {
                        await a.Engine.Disconnect(a.User.Id, a.Account.Links.Single().Id, default);
                        await net.Link(a, b, new(Clears: true), new(Clears: true));
                    }
                    if (then == "imports and undoes") a.Import(1, played: true)();
                    await net.Poll();
                    check(b.Show(1) == "B=50" && a.Trakt.Count == sent && a.Account.Conflicts.Count == 0, $"older progress is nothing new, {what}: {Files(a, 1)} {b.Show(1)} {string.Join(" ", a.Trakt.Skip(sent))}");
                    b.Play(1, 60);
                    await net.Poll();
                    check(Files(a, then == "loses the other one" ? last : 1) == "60", $"and what others play then arrives, {what}: {Files(a, 1, version)}");
                }
        // The user chose what another server had played before this one, and then starts it again and stops at once.
        foreach (var here in new[] { true, false })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            var version = a.Version(1);
            b.Play(1, 50);
            a.Play(version, 20);
            await net.Poll();
            await (here ? a : b).Choose(1, p => p.Position == TimeSpan.FromMinutes(50).Ticks);
            await net.Poll();
            check(net.Row(1) == "A=50 B=50 C=0", $"the choice is applied, here {here}: {net.Row(1)}");
            a.Begin(1);
            a.Play(1, 0);
            a.Rate(version, 8);
            await net.Poll();
            check(b.Show(1) == "B=50", $"what was not chosen is older than the choice, here {here}: {b.Show(1)}");
            await Later(net, a, "50", $"after a choice, here {here}");
            b.Play(1, 60);
            await net.Poll();
            check(net.Row(1) == "A=60 B=60 C=60", $"and nobody asks about it again, here {here}: {net.Row(1)}");
        }
        // The clock of the server that had played it is behind, so the older progress of another version looks newer.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1);
            a.Play(version, 20);
            await net.Poll();
            b.Play(1, 50);
            await net.Poll();
            a.Quiet(version, false, 20, DateTime.UtcNow.AddMinutes(3));
            a.Begin(1);
            a.Play(1, 0);
            a.Delete(version);
            a.Rate(1, 8);
            await net.Poll();
            check(b.Show(1) == "B=50", $"starting it again removes nothing, whatever the clocks say: {b.Show(1)}");
            b.Play(1, 60);
            await net.Poll();
            check(Files(a, 1) == "60", $"nor does it ask later: {Files(a, 1)}");
        }
        // What another version had long ago says nothing about what was started again, or about what another plugin emptied.
        // Starting a title again does not remove its mark, so only a plugin empties what was watched.
        foreach (var (played, plugin) in new[] { (50, false), (50, true), (-1, true) })
        foreach (var watched in new[] { true, false })
        foreach (var rate in new[] { true, false })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Play(1, played);
            await net.Poll();
            var version = a.Version(1);
            a.Quiet(version, watched, watched ? 0 : 20, DateTime.UtcNow.AddDays(-300));
            await net.Poll();
            var known = played < 0 ? "B=seen" : "B=50";
            check(b.Show(1) == known, $"what a version had long ago does not hide what was played, {played} {watched}: {b.Show(1)}");
            if (plugin) a.Clear(1);
            else
            {
                a.Begin(1);
                a.Play(1, 0);
            }
            await net.Poll();
            a.Delete(version);
            await net.Poll();
            if (rate) a.Rate(1, 8);
            else b.Play(1, played < 0 ? -1 : 60);
            await net.Poll();
            check(b.Show(1) == (rate || played < 0 ? known : "B=60") && a.Account.Conflicts.Count == 0,
                $"nothing is removed nor asked, whatever another version had, played {played}, plugin {plugin}, watched {watched}, rate {rate}: {Files(a, 1)} {b.Show(1)} {a.Account.Conflicts.Count}");
        }
        // The title that was started again gets another ID before the version that was watched long ago is deleted.
        foreach (var rate in new[] { true, false })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var (version, watched) = (a.Version(1), a.Version(1));
            a.Quiet(watched, true, 0, DateTime.UtcNow.AddDays(-300));
            await net.Poll();
            a.Play(version, 50);
            await net.Poll();
            a.Begin(version);
            a.Play(version, 0);
            await net.Poll();
            a.Delete(1);
            a.Join(version, null);
            a.Join(watched, version);
            await net.Poll();
            a.Delete(watched);
            await net.Poll();
            if (rate) a.Rate(version, 8);
            else b.Play(1, 60);
            await net.Poll();
            check(b.Show(1) == (rate ? "B=50" : "B=60") && a.Account.Conflicts.Count == 0,
                $"a title started again is still so with another ID, rate {rate}: {b.Show(1)} {a.Account.Conflicts.Count}");
        }
        // Another plugin marks the main version of a title that was started again, and that file is deleted.
        foreach (var old in new[] { 0, 20 })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var (version, other) = (a.Version(1), a.Version(1));
            if (old > 0) a.Quiet(other, false, old, DateTime.UtcNow.AddDays(-300));
            await net.Poll();
            a.Play(version, 50);
            await net.Poll();
            a.Begin(version);
            a.Play(version, 0);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow);
            await net.Poll();
            a.Delete(1);
            a.Join(version, null);
            a.Join(other, version);
            await net.Poll();
            a.Mark(version, true);
            await net.Poll();
            check(b.Show(1) == "B=seen", $"the user marks it, which is not what the other plugin did, {old}: {b.Show(1)}");
        }
        // A program, or another plugin, empties every file of the title.
        foreach (var plugin in new[] { false, true })
            foreach (var played in new[] { -1, 50 })
                foreach (var last in new[] { false, true })
                {
                    if (plugin && played != -1) continue;
                    using var net = new Network(1, "A", "B", "C");
                    var (a, b) = (net.Sites["A"], net.Sites["B"]);
                    await net.Link(a, b, new(Clears: true), new(Clears: true));
                    var version = a.Version(1);
                    a.Play(1, 20);
                    await net.Poll();
                    a.Play(version, played);
                    await net.Poll();
                    foreach (var file in last ? new[] { 1, version } : [version, 1])
                        if (plugin) a.Clear(file);
                        else a.Erase(file);
                    await net.Poll();
                    var what = $"plugin {plugin}, played {played}, the last one last {last}";
                    check(Files(a, 1) == "0" && b.Show(1) == (!plugin ? "B=0" : "B=seen"), $"the title is empty, {what}: {net.Row(1)}");
                    await Later(net, a, "0", what);
                }
        // The user unmarks the title and plays it while an import that unmarks it waits.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1);
            a.Quiet(version, true, 0, DateTime.UtcNow.AddDays(-3));
            a.Import(1, played: false, meanwhile: () =>
            {
                a.Mark(1, false);
                a.Play(version, 30);
            });
            a.Rate(1, 8);
            await net.Poll();
            check(Files(a, 1) == "30" && b.Show(1) == "B=30", $"an import does not remove what was played while it waited: {Files(a, 1)} {b.Show(1)}");
        }
        // Another version is started and stopped at once, which says nothing about the one that shows the title.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1);
            a.Play(version, 20);
            await net.Poll();
            b.Play(1, 50);
            await net.Poll();
            a.Begin(version);
            a.Play(version, 0);
            check(a.Account.Restarted.Count == 0 && Files(a, 1) == "50", $"a version that was not the last one is emptied: {a.Account.Restarted.Count} {Files(a, 1)}");
            a.Lose(1);
            await net.Poll();
            check(Files(a, version) == "50", $"and it takes what others had played when it is the only one: {Files(a, version)}");
        }
        // Another server is linked before the next poll after a better file was added.
        foreach (var by in new[] { "A", "B" })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            net.Sites[by].Play(1, 62);
            await net.Poll();
            var better = a.Version(1);
            a.Join(better, null);
            a.Join(1, better);
            await Later(net, a, "62", $"when a better file was added just before, {by} had played it");
        }
        // The title is not watched, so an import that says so changes nothing.
        foreach (var inside in new[] { false, true })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1);
            var file = inside ? version : 1;
            a.Play(file, 50);
            await net.Poll();
            var undo = a.Import(1, played: false);
            a.Rate(1, 8);
            await net.Poll();
            check(Files(a, file) == "50" && b.Show(1) == "B=50", $"an import without changes leaves the progress, in a version {inside}: {Files(a, file)} {b.Show(1)}");
            undo();
            check(Files(a, file) == "50", $"nor does undoing it change anything, in a version {inside}: {Files(a, file)}");
        }
        // The import is of another cut, which is in another library, and Jellyfin marks both.
        foreach (var played in new[] { true, false })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Connect(false);
            var cut = a.Version(1, 150, kids: true);
            a.Play(1, played ? 40 : -1);
            await net.Poll();
            var before = (B: b.Show(1), Trakt: a.Trakt.Count);
            a.Import(cut, played: played);
            a.Rate(1, 8);
            await net.Poll();
            check(b.Show(1) == before.B && a.Trakt.Count == before.Trakt && a.Account.Imported.Keys.Single() == a.Films[0].Id, $"an import of another cut is no activity of this one, {played}: {b.Show(1)} {string.Join(" ", a.Trakt.Skip(before.Trakt))}");
        }
        // An episode, which another server knows by its series.
        foreach (var by in new[] { "A", "B" })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            int[] parts = [.. new[] { a, b }.Select(s => s.Episode(s.Series(("Tvdb", "9")), 3))];
            net.Sites[by].Play(parts[0], 20);
            await net.Poll();
            var undo = a.Import(parts[0], played: true);
            await net.Poll();
            check(Files(a, parts[0]) == "seen" && b.Show(parts[1]) == "B=20", $"an imported episode is no activity, {by} had played it: {Files(a, parts[0])} {b.Show(parts[1])}");
            undo();
            await net.Poll();
            b.Play(parts[1], 60);
            await net.Poll();
            check(Files(a, parts[0]) == "60", $"and undoing it leaves nothing behind, {by} had played it: {Files(a, parts[0])}");
        }
        // The new file had an old mark, which an import removes.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            b.Play(1, 70);
            await net.Poll();
            a.Delete(1);
            a.Again(1);
            a.Quiet(1, true, 0, DateTime.UtcNow.AddDays(-9));
            a.Import(1, played: false);
            await net.Poll();
            check(Files(a, 1) == "0" && b.Show(1) == "B=70", $"a new file that an import has emptied stays so: {Files(a, 1)} {b.Show(1)}");
        }
        // The user cannot see the main version, which the import marks too.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1, kids: true);
            a.Gone.Add(a.Films[0].Id);
            a.Play(version, 45);
            await net.Poll();
            var undo = a.Import(version, played: true);
            check(a.Account.Recorded().Single() == a.Films[version - 1].Id && b.Show(1) == "B=45", $"an import records nothing of a file that the user cannot see: {a.Account.Recorded().Length} {b.Show(1)}");
            undo();
            check(a.Account.Recorded().Single() == a.Films[version - 1].Id && a.Account.Imported.Count == 0, "nor does undoing it");
        }
        // The version that was watched is a title of its own now, so what the other one has says nothing about it.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var version = a.Version(1);
            a.Play(version, 40);
            await net.Poll();
            a.Join(version, null);
            a.Clear(1);
            await net.Poll();
            check(a.Account.Imported.Count == 0 && b.Show(1) == "B=40", $"a version that was separated keeps what was played: {a.Account.Imported.Count} {b.Show(1)}");
        }
        // The user sees only two of the versions, in another library. The first one stands for the title, and is then the only one.
        foreach (var hidden in new[] { false, true })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            int[] versions = [.. new[] { a.Version(1, kids: true), a.Version(1, kids: true) }.OrderBy(v => a.Films[v - 1].Id)];
            a.Gone.Add(a.Films[0].Id);
            a.Play(versions[1], -1);
            a.Quiet(versions[0], false, 0, null);
            await net.Poll();
            if (hidden) a.Gone.Add(a.Films[versions[1] - 1].Id);
            else a.Clear(versions[1]);
            a.Clear(versions[0]);
            await Later(net, a, hidden ? "seen" : "0", $"a version that stands for a title whose main one is hidden, the other one hidden {hidden}");
            check(b.Show(1) == "B=seen", "and nobody loses it: " + b.Show(1));
        }
        // It is emptied while the plugin is off.
        {
            using var net = new Network(2, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            var version = a.Version(1);
            a.Play(version, 40);
            a.Import(2, played: true);
            await net.Poll();
            a.Quiet(version, false, 0, null);
            await Later(net, a, "0", "but not what was emptied without the plugin");
            a.Rate(1, 8);
            await net.Poll();
            check(b.Show(1) == "B=40", $"which is no activity, also when the user rates it later: {b.Show(1)}");
        }
        // What an import had marked becomes history when the account is linked, and then it is undone.
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Quiet(a.Version(1), false, 0, DateTime.UtcNow.AddDays(-3));
            a.Store.Update(a.User.Id, x => true);
            var undo = a.Import(1, played: true);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            await net.Poll();
            check(net.Row(1) == "A=seen B=seen C=0", "an import is history for a new link: " + net.Row(1));
            undo();
            await Later(net, a, "0", "but not when it was undone");
        }
        // The file is replaced, and an import marks the new one before the next poll.
        foreach (var by in new[] { "A", "B" })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b, new(Clears: true), new(Clears: true));
            net.Sites[by].Play(1, 70);
            await net.Poll();
            a.Delete(1);
            a.Again(1);
            a.Quiet(1, false, 7, DateTime.UtcNow.AddDays(-9));
            a.Import(1, played: true)();
            await net.Poll();
            await Later(net, a, "70", $"{by} had played the file that was replaced just before the import");
            b.Play(1, 80);
            await net.Poll();
            check(a.Show(1) == "A=80", $"and nobody is asked: {a.Show(1)}");
        }
        // Another plugin marks the file that has taken the place of the one that was played, and then takes it back.
        foreach (var by in new[] { "A", "B" })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            net.Sites[by].Play(1, 40);
            await net.Poll();
            b.Online = false;
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow);
            a.Clear(1);
            a.Mark(1, true);
            b.Online = true;
            await net.Poll();
            check(net.Row(1) == "A=seen B=seen", $"the user marks what another plugin had marked before, {by} had played it: {net.Row(1)}");
        }
        // It brings a position, and the user starts the title again and stops at once.
        foreach (var by in new[] { "A", "B" })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            net.Sites[by].Play(1, 40);
            await net.Poll();
            b.Online = false;
            a.Delete(1);
            a.Again(1);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow, 50);
            a.Play(1, 0);
            b.Play(1, 80);
            b.Online = true;
            await net.Poll();
            check(net.Row(1) == "A=80 B=80", $"what an import had brought is not there any more, {by} had played it: {net.Row(1)}");
        }
    }

    // The main version was watched before linking, in a library that the user could not see then.
    private static async Task Watched(Action<bool, string> check)
    {
        foreach (var mode in new[] { "Future", "Merge" })
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var other = a.Version(1);
            a.Quiet(1, true, 0, DateTime.UtcNow.AddYears(-2));
            a.Delete(1, hide: true);
            a.Delete(other, hide: true);
            await net.Link(a, b, new(Services: 7, Clears: true), new(Services: 7, Clears: true), mode);
            a.Connect(true);
            await net.Poll();
            a.Gone.Clear();
            a.Play(other, 30);
            await net.Poll();
            check(a.Account.Expected(a.Films[0].Id) == -1, $"it is known as watched since before, {mode}");
            check(b.Show(1) == "B=0" && a.Trakt.Count == 0, $"watching it again in another version is not a new view, {mode}: {b.Show(1)} {string.Join(" ", a.Trakt)}");
            b.Play(1, 50);
            await b.Poll();
            a.Mark(other, false);
            await net.Poll();
            check(!a.Asks(1) && !b.Asks(1), $"removing the mark from the other version asks nothing, {mode}: {net.Row(1)}");
            a.Play(other, -1);
            await net.Poll();
            check(b.Show(1) == "B=seen", $"and finishing it counts, {mode}: {b.Show(1)}");
        }
    }

    // Jellyfin shows both versions when they are in different libraries.
    private static async Task Libraries(Action<bool, string> check)
    {
        var (net, a, b) = await Two();
        using var _ = net;
        var other = a.Version(1, kids: true);
        a.Play(other, 30);
        await net.Poll();
        b.Play(1, 60);
        await net.Poll();
        check(net.Row(1) == "A=60 B=60" && a.Account.Pending.Length == 0, "versions in two libraries are one title: " + net.Row(1));
        b.Play(1, -1);
        await net.Poll();
        check(net.Row(1) == "A=seen B=seen" && Files(a, other) == "seen", "the end reaches both");
        a.Watching = a.Films[1].Id;
        b.Play(1, 20);
        b.Mark(1, false);
        await net.Poll();
        check(Files(a, 1, other) == "seen? seen", "nothing is written while any of them is playing");
        a.Watching = null;
        await net.Poll();
        check(Files(a, 1, other) == "0 0", "but afterwards");

        // The file is replaced by two, in two libraries.
        a.Play(1, 30);
        await net.Poll();
        var known = a.Account.Known(a.Films[0].Id)!.Id;
        a.Delete(1);
        a.Delete(other);
        var next = a.Other(1, 100, "");
        a.Keep(next, 30);
        a.Version(next, kids: true);
        await net.Poll();
        check(a.Account.Known(a.Films[next - 1].Id)?.Id == known, "what is known passes to the main one of the new files");
    }

    // The user cannot see the main version.
    private static async Task Hidden(Action<bool, string> check)
    {
        foreach (var files in new[] { 1, 2 })
        foreach (var first in new[] { 0, files - 1 }.Distinct())
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var versions = Enumerable.Range(0, files).Select(_ => a.Version(1, kids: true)).ToArray();
            a.Delete(1, hide: true);
            a.Play(versions[first], 30);
            await net.Poll();
            check(b.Show(1) == "B=30", $"what is played in a version is shared without its main one, {files} {first}");
            b.Play(1, 60);
            await net.Poll();
            check(Files(a, versions).Split(' ').Contains("60") && a.Account.Conflicts.Count == 0, "and it receives what others play");
            a.Play(versions[^1], 70);
            await net.Poll();
            check(b.Show(1) == "B=70" && a.Account.Conflicts.Count == 0, "any of them goes on");
            b.Play(1, -1);
            await net.Poll();
            check(versions.All(v => Files(a, v) == "seen"), "the end reaches all of them");
            b.Mark(1, false);
            await net.Poll();
            check(versions.All(v => Files(a, v) == "0") && a.Account.Conflicts.Count == 0, "and so does a removed mark");
        }
    }

    // Another file starts to stand for the title, and it goes on from what was known.
    private static async Task Standing(Action<bool, string> check)
    {
        foreach (var (how, old) in new[] { ("hidden", 0), ("hidden", 30), ("deleted", 0), ("deleted", 30), ("merged", 0), ("merged at once", 0) })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = how.StartsWith("merged") ? 0 : a.Version(1, kids: how == "hidden");
            if (old > 0) a.Play(other, old);
            await net.Poll();
            b.Play(1, 20);
            await net.Poll();
            a.Play(1, 40);
            await net.Poll();
            if (how == "hidden") a.Delete(1, hide: true);
            else if (how == "deleted") a.Lose(1);
            else a.Join(1, other = a.Other(1, 100, ""));
            if (how != "merged at once") await net.Poll();
            if (how == "deleted" && old == 0)
            {
                a.Rate(other, 8);
                await net.Poll();
                check(b.Show(1) == "B=40", "rating the file that is left, which is empty, takes nothing from the others: " + b.Show(1));
            }
            a.Play(other, 50);
            await net.Poll(3);
            check(b.Show(1) == "B=50", $"{how}, with {old} in the other file, A goes on: {b.Show(1)}");
            b.Play(1, 60);
            await net.Poll(3);
            check(Files(a, other) == "60", $"{how}, with {old} in the other file, B goes on: {Files(a, 1, other)}");
        }
        // Also when there is one more copy that nobody has grouped.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Play(1, 40);
            await net.Poll();
            var wide = a.Other(1, 100, "");
            a.Other(1, 100, "");
            a.Join(1, wide);
            await net.Poll();
            check(a.Account.Local.Keys.Single() == a.Films[wide - 1].Id, "what is known of a file passes to the main one of its group");
        }
        // What others played is there again, and what is older in the file that is left is no progress of its own.
        foreach (var old in new[] { 0, 30 })
            foreach (var hide in new[] { false, true })
            {
                var (net, a, b) = await Two();
                using var _ = net;
                var other = a.Version(1, kids: hide);
                if (old > 0) a.Play(other, old);
                await net.Poll();
                b.Play(1, 60);
                await net.Poll();
                if (hide) a.Delete(1, hide: true); else a.Lose(1);
                await net.Poll(2);
                check(Files(a, other) == "60" && !b.Asks(1), $"what B played, hidden {hide}, with {old} in the other file: {Files(a, other)}");
                b.Play(1, 70);
                await net.Poll(2);
                check(Files(a, other) == "70", $"and what B plays next, hidden {hide}, with {old} in the other file: {Files(a, other)}");
            }
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1, kids: true);
            a.Play(1, -1);
            await net.Poll();
            a.Delete(1, hide: true);
            await net.Poll();
            a.Mark(other, false);
            await net.Poll(2);
            check(b.Show(1) == "B=0", "a mark is removed in the file that is left: " + b.Show(1));
        }
        // The user cannot see the main one, and a file with a lower ID is added.
        for (var i = 0; ; i++)
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var first = a.Version(1, kids: true);
            a.Delete(1, hide: true);
            b.Play(1, 20);
            await net.Poll();
            a.Play(first, 40);
            await net.Poll();
            var second = a.Version(1, kids: true);
            if (a.Films[second - 1].Id.CompareTo(a.Films[first - 1].Id) > 0 && i < 100) continue;
            await net.Poll();
            a.Play(first, 50);
            await net.Poll(2);
            check(b.Show(1) == "B=50", "a file with a lower ID is added: " + b.Show(1));
            break;
        }
    }

    // What Jellyfin shows of a title with several versions.
    private static async Task Shown(Action<bool, string> check)
    {
        // The user chooses what B did, which is older than what A has in another version.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            b.Play(1, 60);
            a.Play(other, 30);
            a.Play(1, 40);
            await net.Poll();
            await a.Choose(1, p => p.Origin == b.Node);
            await net.Poll();
            check(a.Show(1) == "A=60", $"Jellyfin offers what the user chose: {a.Show(1)}, {Files(a, 1, other)}");
        }
        // It was watched before a second file was started, and it is still watched.
        foreach (var mode in new[] { "Merge", "Future" })
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Mark(1, true);
            var other = a.Version(1);
            if (mode == "Merge") a.Play(other, 30);
            await net.Link(a, b, mode: mode);
            if (mode == "Future") a.Play(other, 30);
            await net.Poll();
            check(b.Show(1) == (mode == "Merge" ? "B=seen" : "B=0"), $"a watched title that is started again in another file, {mode}: {b.Show(1)}");
        }
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Mark(1, true);
            a.Play(a.Version(1), 30);
            b.Play(1, 50);
            await net.Link(a, b);
            await net.Poll();
            await a.Choose(1, p => p.Played);
            await net.Poll();
            check(!a.Asks(1) && net.Row(1) == "A=seen B=seen", $"the user can keep the mark: {net.Row(1)}");
        }
        // Another plugin marks it, with an old date.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            a.Play(a.Version(1), 30);
            await net.Poll();
            a.Bring(1, DateTime.UtcNow.AddDays(-3));
            check(a.Account.Imported.GetValueOrDefault(a.Films[0].Id) == -1, "a mark on the main file counts, whatever was played later");
        }
        // The clock of B is five minutes ahead.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            b.Lies = (_, reply) => reply.Frame is not { } frame ? reply : reply with { Digest = null,
                Frame = frame with { Points = [.. frame.Points.Select(p => p.Origin == b.Node ? p with { At = p.At.AddMinutes(5) } : p)] } };
            b.Play(1, 20);
            await net.Poll();
            a.Play(other, 40);
            await net.Poll();
            check(a.Show(1) == "A=40", "what is played here is later than what came from a clock that is ahead: " + a.Show(1));
            b.Play(1, 60);
            await net.Poll();
            check(a.Show(1) == "A=60", "and it goes on: " + a.Show(1));
        }
    }

    private static async Task Cuts(Action<bool, string> check)
    {
        // One is finished and deleted, and the other started, before anyone asks.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var extended = a.Other(1, 130, " - Extended");
            a.Connect(false);
            await net.Poll();
            b.Online = false;
            a.Play(1, -1);
            a.Delete(1);
            a.Play(extended, 10);
            await a.Poll();
            b.Online = true;
            await net.Poll(2);
            check(b.Show(1) == "B=seen" && a.Trakt.Count == 2, $"a cut that is not there is another one: {b.Show(1)} {string.Join(" ", a.Trakt)}");
        }
        // The user cannot see the main one. Which of the others stands for it does not depend on their IDs.
        for (var (i, done) = (0, new HashSet<bool>()); done.Count < 2 && i < 100; i++)
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var normal = a.Version(1, kids: true);
            var extended = a.Version(1, 130, " - Extended", kids: true);
            if (!done.Add(a.Films[normal - 1].Id.CompareTo(a.Films[extended - 1].Id) < 0)) continue;
            a.Delete(1, hide: true);
            a.Play(normal, 30);
            await net.Poll();
            b.Play(1, 60);
            await net.Poll();
            check(net.Row(1).EndsWith("B=60") && Files(a, normal, extended) == "60 0", $"the version of the same cut stands for the title: {Files(a, normal, extended)}");
        }
        // What the user played in the main version before losing it.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1, kids: true);
            a.Play(1, 50);
            await net.Poll();
            a.Delete(1, hide: true);
            b.Play(1, 60);
            await net.Poll();
            check(Files(a, other) == "60" && a.Account.Conflicts.Count == 0, "a version that the user cannot see says nothing");
        }
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Version(1, 130, " - Extended");
            a.Play(1, -1);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(net.Row(1) == "A=0 B=0" && Files(a, longer) == "0", "a removed mark also leaves the other cuts, or Jellyfin would still show it: " + net.Row(1));
            a.Play(longer, 50);
            b.Mark(1, true);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(Files(a, longer) == "50" && b.Show(1) == "B=0", "but not their progress");
            a.Mark(1, true);
            a.Play(longer, 70);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(Files(a, longer) == "70" && b.Show(1) == "B=0", "nor the one of a replay");
        }
        // Also when the other cut appears apart, because it is in another library.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Version(1, 130, " - Extended", kids: true);
            var there = b.Other(1, 130, " - Extended");
            b.Play(there, 60);
            await net.Poll();
            a.Play(longer, 80);
            await net.Poll();
            check(Files(b, 1, there) == "0 60" && Files(a, longer) == "80" && a.Account.Conflicts.Count == 0, "a cut that is grouped with the main one is not exchanged");
            a.Play(longer, -1);
            await net.Poll();
            check(Files(b, 1, there) == "seen 60", "but Jellyfin marks the main one when it is finished");
        }
    }

    // Old progress in another version of the title is not a change.
    private static async Task Older(Action<bool, string> check)
    {
        foreach (var how in new[] { "restart", "cut" })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            a.Play(1, 20);
            await net.Poll();
            a.Play(other, 30);
            await net.Poll();
            a.Play(how == "restart" ? other : a.Version(1, 130, " - Extended"), how == "restart" ? 0 : 50);
            await net.Poll();
            b.Play(1, 60);
            await net.Poll();
            check(b.Show(1) == "B=60" && a.Account.Conflicts.Count == 0, "what is left in another version does not ask: " + how);
        }
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            a.Play(1, 20);
            await net.Poll();
            a.Play(other, 30);
            await net.Poll();
            // The title has a state that an import wrote.
            a.Store.Update(a.User.Id, x => { x.Imported[a.Films[0].Id] = 1; return true; });
            a.Play(other, 0);
            b.Play(1, 60);
            await net.Poll();
            check(a.Account.Conflicts.Count == 1, "an imported state still does");
        }
        // The user chooses an event that is older than what this server played in another version.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            b.Play(1, 60);
            a.Play(other, 30);
            await net.Poll();
            await a.Choose(1, p => p.Origin == b.Node);
            await net.Poll();
            check(net.Row(1) == "A=60 B=60", "Jellyfin offers what the user has chosen: " + net.Row(1));
        }
    }

    private static async Task Episodes(Action<bool, string> check)
    {
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var (here, there) = (a.Episode(a.Series(("Tvdb", "9")), 0), b.Episode(b.Series(("Tvdb", "9")), 0));
            await net.Link(a, b);
            a.Play(here, 20);
            await net.Poll();
            check(b.Show(there) == "B=20", "an episode can have the number zero");
        }
        // B has two episodes in one file of an excluded library, and the others have them apart.
        foreach (var deleted in new[] { false, true })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            var (fromA, fromC) = (a.Series(("Tvdb", "9")), c.Series(("Tvdb", "9")));
            var (third, fourth, fifth) = (a.Episode(fromA, 3), a.Episode(fromA, 4), a.Episode(fromA, 5));
            foreach (var n in new[] { 3, 4, 5 }) c.Episode(fromC, n);
            var both = b.Episode(b.Series(("Tvdb", "9")), 3, 4, kids: true);
            await net.Link(a, b);
            await net.Link(b, c, new(Exclude: [Site.KidsLibrary]));
            b.Play(both, 10);
            await net.Poll();
            if (deleted) b.Delete(both);
            foreach (var e in new[] { third, fourth, fifth }) a.Play(e, 20);
            await net.Poll();
            check(Files(c, third, fourth, fifth) == "0 0 20", $"every episode of an excluded file stays here, deleted {deleted}: {Files(c, third, fourth, fifth)}");
        }
    }

    private static async Task Services(Action<bool, string> check)
    {
        static string Sent(Site site) => string.Join(" ", site.Trakt.Select(t => t.Contains("sync/history") ? "seen" : "pause"));
        // The copy of B is another release, and it was started there before.
        foreach (var linked in new[] { false, true })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var there = b.Other(1, 130, " - Extended");
            b.Delete(1);
            a.Connect(linked);
            await net.Poll();
            b.Play(there, 10);
            await net.Poll();
            a.Play(1, -1);
            await net.Poll();
            check(Sent(a).Split(' ')[^1] == "seen", $"another cut on a linked server does not stop the services, linked {linked}: {Sent(a)}");
        }
        // Only one of the two versions of A has the identifiers of the episode.
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var show = a.Series(("Tvdb", "9"));
            var (bare, named) = (a.Episode(show, 1, kids: true), a.Episode(show, 1, ids: ("Tvdb", "901")));
            a.Join(bare, named);
            var there = b.Episode(b.Series(("Tvdb", "9")), 1);
            await net.Link(a, b, new(Services: 7), new(Services: 7));
            a.Connect(true);
            await net.Poll();
            b.Play(there, -1);
            await net.Poll();
            check(a.Trakt.Count == 1 && a.Trakt[0].Contains("901"), $"the identifiers of any version are used: {string.Join(" ", a.Trakt)}");
        }
        // Two cuts on the same server.
        foreach (var (first, sent) in new[] { (40, "seen"), (-1, "seen seen") })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Other(1, 130, " - Extended");
            a.Connect(false);
            await net.Poll();
            a.Play(1, first);
            a.Play(longer, -1);
            await net.Poll();
            check(Sent(a) == sent, $"each cut is sent, without progress from before the last one: {Sent(a)}");
        }
        // Only A knows the identifier that Trakt needs.
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Episode(a.Series(("Tvdb", "9")), 1, ids: ("Tvdb", "901"));
            var there = b.Episode(b.Series(("Tvdb", "9")), 1);
            await net.Link(a, b, new(Services: 7), new(Services: 7));
            a.Connect(true);
            await net.Poll();
            b.Play(there, -1);
            await net.Poll();
            check(Sent(a) == "seen" && a.Trakt[0].Contains("901"), "a service receives the identifiers of the server that has its account: " + Sent(a));
        }
    }

    // A shares with B and D, and with C except for what is in one of its libraries.
    private static async Task<(Network Net, Site A, Site B, Site C, Site D)> Four(int films, Action<Site>? first = null)
    {
        var net = new Network(films, "A", "B", "C", "D");
        var (a, b, c, d) = (net.Sites["A"], net.Sites["B"], net.Sites["C"], net.Sites["D"]);
        first?.Invoke(a);
        await net.Link(a, b);
        await net.Link(a, d);
        await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
        return (net, a, b, c, d);
    }

    // What others play of a title of an excluded library, whatever A knows of it.
    private static async Task Excluded(Action<bool, string> check)
    {
        foreach (var (how, stays) in new[]
        {
            ("", true), ("delete", true), ("again", false), ("other", false), ("some", true), ("some delete", true), ("none", true), ("none delete", true), ("hide 999", false), ("own hide 999", false), ("own hide 999 delete", false), ("hide 999 delete", false),
            ("999 delete", false), ("999 101 delete", true), ("999 unseen", true), ("main", false), ("main delete", false), ("play some delete", true), ("restart delete", true), ("damaged", true)
        })
        {
            var (net, a, b, c, d) = await Four(3, s => { if (!how.StartsWith("main")) s.Kids.Add(s.Films[0].Id); });
            using var _ = net;
            foreach (var s in new[] { a, b }) s.Number(1, "Imdb", "tt0000101");
            foreach (var s in new[] { b, c, d }) s.Number(3, "Tmdb", "999");
            await net.Poll();
            foreach (var step in how.Split(' '))
            {
                if (step == "delete") a.Delete(1);
                else if (step == "again") { a.Delete(1); a.Again(1); }
                else if (step == "other") { a.Delete(1); a.Kids.Remove(a.Films[a.Other(1, 100, "") - 1].Id); }
                else if (step == "some") a.Number(1, "Tmdb", null);
                else if (step == "none") foreach (var service in new[] { "Tmdb", "Imdb" }) a.Number(1, service, null);
                else if (step == "hide") a.Delete(1, hide: true);
                else if (step is "999" or "101") { a.Number(1, "Tmdb", step); a.Number(1, "Imdb", null); }
                else if (step == "play") b.Play(1, 20);
                else if (step == "own") a.Play(1, 20);
                else if (step == "unseen") { a.Number(1, "Tmdb", "101"); a.Play(1, 20); a.Number(1, "Tmdb", null); }
                else if (step is "restart" or "damaged") a.Again(step == "damaged");
                await net.Poll();
            }
            d.Play(1, 45);
            if (how.Contains("999")) d.Play(3, 46);
            await net.Poll(3);
            check(c.Show(1) == (stays ? "C=0" : "C=45") && d.Show(1) == "D=45", $"what others play of a film of an excluded library, after \"{how}\": {net.Row(1)}");
            if (how.Contains("999")) check(c.Show(3) == (stays && !how.Contains("unseen") ? "C=46" : "C=0"), $"and the one that it was taken for, after \"{how}\": {net.Row(3)}");
        }

        // Only B knows both of its identifiers.
        foreach (var deleted in new[] { false, true })
        {
            var (net, a, b, c, d) = await Four(1, s =>
            {
                s.Kids.Add(s.Films[0].Id);
                s.Number(1, "Imdb", "tt0000101");
                s.Number(1, "Tmdb", null);
            });
            using var _ = net;
            b.Number(1, "Imdb", "tt0000101");
            b.Play(1, 30);
            await net.Poll();
            if (deleted) a.Delete(1);
            d.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && d.Show(1) != "D=0", $"another server can tell that it is the excluded film, deleted {deleted}: {net.Row(1)}");
        }

        // The file has just been added, and C asks before A looks at the library.
        {
            var (net, a, b, c, d) = await Four(1);
            using var _ = net;
            var (fromC, fromD) = (c.Series(("Tvdb", "9")), d.Series(("Tvdb", "9")));
            var (heard, played) = (c.Episode(fromC, 4), d.Episode(fromD, 4));
            await net.Poll();
            a.Episode(a.Series(("Tvdb", "9")), 3, 4, kids: true);
            a.Number(a.Version(1, kids: true), "Tmdb", null);
            d.Play(played, 20);
            d.Play(1, 20);
            await c.Poll();
            check(Files(c, heard, 1) == "0 0", $"a file that has just been added is excluded too: {Files(c, heard, 1)}");
        }

        // The exclusion is not saved yet, or the account that has it cannot be read now.
        {
            var (net, a, b) = await Two(2);
            using var _ = net;
            foreach (var film in new[] { 1, 2 }) b.Play(film, 30);
            await net.Poll();
            a.Delete(1);
            int Left(params Guid[] libraries) => a.Engine.Catalog.Restrict(a.User, new(Exclude: libraries), new([b.Node], [.. a.Account.Applied.Values], [])).Points.Length;
            check(Left() == 2 && Left(Site.KidsLibrary) == 1, "rules that are not saved are tried with what was deleted");
            a.Store.Update(a.User.Id, x => { x.Links = [x.Links[0] with { Rules = new(Exclude: [Site.KidsLibrary]) }]; return true; });
            a.Engine.Catalog.Remember();
            var file = a.Damage();
            a.Engine.Catalog.Remember();
            check(a.Store.Excluded.Current.Titles.Count == 1, "what an account excludes is kept while it cannot be read");
            File.Delete(file);
            a.Engine.Catalog.Remember();
            check(a.Store.Excluded.Current.Titles.Count == 0, "but not once it does not exist");
        }

        // What A plays and deletes at once, before C has asked, or before the library is excluded.
        foreach (var known in new[] { true, false })
        {
            using var net = new Network(2, "A", "C", "D");
            var (a, c, d) = (net.Sites["A"], net.Sites["C"], net.Sites["D"]);
            a.Kids.Add(a.Films[0].Id);
            await net.Link(a, d, new(Exclude: [Site.MainLibrary]));
            if (known) await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            await net.Poll();
            foreach (var film in new[] { 1, 2 }) { a.Play(film, -1); a.Delete(film); }
            if (!known) await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            await net.Poll();
            check(c.Show(1) == "C=0" && c.Show(2) == (known ? "C=seen" : "C=0") && d.Show(1) == "D=seen" && d.Show(2) == "D=0",
                $"a deleted film is shared when it is known that it was in another library, {known}: {net.Row(1)}, {net.Row(2)}");
        }

        // The version in the excluded library is not the main one.
        foreach (var how in new[] { "", "none", "version", "version delete" })
        {
            var (net, a, b, c, d) = await Four(1);
            using var _ = net;
            var other = a.Version(1, kids: true);
            if (how.Contains("version")) a.Number(other, "Tmdb", null);
            await net.Poll();
            if (how == "none") foreach (var file in new[] { 1, other }) a.Number(file, "Tmdb", null);
            if (how.Contains("delete")) foreach (var file in new[] { 1, other }) a.Delete(file);
            d.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && b.Show(1) == "B=45" && d.Show(1) == "D=45", $"a film with a version in an excluded library, after \"{how}\": {net.Row(1)}");
        }

        // Its identifiers can be those of the series, and its number can be corrected.
        foreach (var how in new[] { "", "series", "another delete", "number", "number delete" })
        {
            Tape.Series show = null!;
            var file = 0;
            var (net, a, b, c, d) = await Four(1, s => file = s.Episode(show = s.Series(("Tvdb", "9")), 3, kids: true));
            using var _ = net;
            var (fromC, fromD) = (c.Series(("Tvdb", "9")), d.Series(("Tvdb", "9")));
            var (third, fourth) = (c.Episode(fromC, 3), c.Episode(fromC, 4));
            foreach (var n in new[] { 3, 4 }) d.Episode(fromD, n);
            await net.Poll();
            foreach (var step in how.Split(' '))
            {
                if (step is "series" or "another") a.Identify(show, step == "series" ? null : "10");
                else if (step == "number") a.Films[file - 1].IndexNumber = 4;
                else if (step == "delete") a.Delete(file);
                await net.Poll();
            }
            foreach (var e in new[] { third, fourth }) d.Play(e, 45);
            await net.Poll(3);
            check(Files(c, third, fourth) == (how.Contains("another") ? "45 45" : how.Contains("number") ? "45 0" : "0 45"), $"an episode of an excluded library, after \"{how}\": {Files(c, third, fourth)}");
        }
    }

    // An administrator gives the excluded library another name, and with it another ID, after a film was deleted.
    private static async Task Moved(Action<bool, string> check)
    {
        VirtualFolderInfo Folder(Guid id, params string[] paths) => new() { ItemId = id.ToString("N"), Locations = paths };
        // Jellyfin does not save the titles of a folder again when it passes to another library.
        {
            var (moved, a1, _, c1, d1) = await Four(2);
            using var done = moved;
            a1.Folders = [Folder(Site.KidsLibrary, "/kids"), Folder(Site.MainLibrary, "/media", "/old")];
            await moved.Poll();
            a1.Kids.Add(a1.Films[0].Id);
            a1.Folders = [Folder(Site.KidsLibrary, "/kids", "/old"), Folder(Site.MainLibrary, "/media")];
            await moved.Poll();
            a1.Delete(1);
            foreach (var film in new[] { 1, 2 }) d1.Play(film, 45);
            await moved.Poll(3);
            check(c1.Show(1) == "C=0" && c1.Show(2) == "C=45", $"a film deleted after its folder passed to the excluded library: {moved.Row(1)}, {moved.Row(2)}");
        }
        var (net, a, b, c, d) = await Four(2, s => s.Kids.Add(s.Films[0].Id));
        using var _ = net;
        a.Folders = [Folder(Site.KidsLibrary, "/kids"), Folder(Site.MainLibrary, "/media")];
        await net.Poll();
        a.Delete(1);
        await net.Poll();
        var next = Guid.NewGuid();
        a.Folders = [Folder(next, "/kids"), Folder(Site.MainLibrary, "/media")];
        foreach (var film in new[] { 1, 2 }) d.Play(film, 45);
        await net.Poll(3);
        check(a.Account.Excluded() is [var now] && now == next && c.Show(1) == "C=0" && c.Show(2) == "C=45", $"a film deleted before its library had another name: {net.Row(1)}, {net.Row(2)}");
        await a.Engine.Disconnect(a.User.Id, a.Account.Links.Single(l => l.Other == c.Node).Id, default);
        await a.Poll();
        check(a.Store.Excluded.Current is { Libraries.Count: 0, Titles.Count: 0 }, "nothing is remembered once nobody excludes the library");
    }

    // C excludes a library, and a film of another one is played and deleted there before the timer reads what each one has.
    private static async Task Early(Action<bool, string> check)
    {
        using (var net = new Network(1, "A", "C"))
        {
            await net.Link(net.Sites["A"], net.Sites["C"], new(Exclude: [Site.KidsLibrary]), new(Exclude: [Site.MainLibrary]));
            bool Knows(string site, Guid library) => net.Sites[site].Store.Excluded.Knows(net.Sites[site].User.Id, [library]);
            check(Knows("A", Site.KidsLibrary) && Knows("C", Site.MainLibrary) && !Knows("A", Site.MainLibrary), "both sides know what they exclude since they are linked");
        }
        foreach (var history in new[] { false, true })
            foreach (var main in new[] { false, true })
            {
                using var net = new Network(2, "A", "C");
                var (a, c) = (net.Sites["A"], net.Sites["C"]);
                await net.Link(a, c);
                await net.Poll();
                if (history) { c.Play(2, 30); await net.Poll(); }
                var link = c.Account.Links.Single();
                c.Engine.Configure(c.User, link.Id, link.Policy with { Exclude = [main ? Site.MainLibrary : Site.KidsLibrary] });
                c.Play(1, 45);
                c.Delete(1);
                await a.Poll();
                check(a.Show(1) == (main ? "A=0" : "A=45"), $"a film deleted right after excluding {(main ? "its" : "another")} library, with history {history}: {net.Row(1)}");
            }
    }

    // One version in the excluded library is enough, whatever identifiers each file has.
    private static async Task Grouped(Action<bool, string> check)
    {
        foreach (var how in new[] { "main", "all" })
        {
            var other = 0;
            var (net, a, b, c, d) = await Four(2, s => s.Number(other = s.Version(1, kids: true), "Tmdb", null));
            using var _ = net;
            a.Age();
            await net.Poll();
            a.Number(1, "Tmdb", "102");
            await net.Poll();
            a.Delete(2);
            if (how == "all") a.Delete(other); else a.Join(other, null);
            a.Delete(1);
            await net.Poll();
            d.Play(2, 45);
            await net.Poll(3);
            check(c.Show(2) == "C=0" && b.Show(2) == "B=45", $"a version without identifiers, whose main one was corrected, after deleting {how}: {net.Row(2)}");
        }
        foreach (var deleted in new[] { false, true })
        {
            var other = 0;
            var (net, a, b, c, d) = await Four(1, s => s.Number(other = s.Version(1, kids: true), "Tmdb", "999"));
            using var _ = net;
            a.Play(1, 30);
            await net.Poll();
            if (deleted) foreach (var file in new[] { 1, other }) a.Delete(file);
            await net.Poll(3);
            check(c.Show(1) == "C=0", $"a version with a wrong number, deleted {deleted}: {net.Row(1)}");
            d.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && b.Show(1) == "B=45", $"and what others play, deleted {deleted}: {net.Row(1)}");
        }
        foreach (var deleted in new[] { false, true })
        {
            var other = 0;
            var (net, a, b, c, d) = await Four(1, s =>
            {
                s.Kids.Add(s.Films[0].Id);
                s.Number(other = s.Version(1), "Tmdb", null);
                s.Number(other, "Imdb", "tt0000101");
            });
            using var _ = net;
            foreach (var s in new[] { b, c, d }) { s.Number(1, "Tmdb", null); s.Number(1, "Imdb", "tt0000101"); }
            await net.Poll();
            if (deleted) foreach (var file in new[] { 1, other }) a.Delete(file);
            d.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && b.Show(1) == "B=45", $"the main one is excluded and its version has other identifiers, deleted {deleted}: {net.Row(1)}");
        }
    }

    // The open file loses the identifiers that others play it by, and the one in the excluded library never had them.
    private static async Task Nameless(Action<bool, string> check)
    {
        foreach (var all in new[] { false, true })
            foreach (var main in new[] { false, true })
            {
                var other = 0;
                var (net, a, b, c, d) = await Four(1, s =>
                {
                    other = s.Version(1);
                    var (kid, open) = main ? (1, other) : (other, 1);
                    s.Kids.Add(s.Films[kid - 1].Id);
                    s.Number(kid, "Tmdb", null);
                    s.Number(open, "Tmdb", "101");
                    s.Number(open, "Imdb", "tt0000101");
                });
                using var _ = net;
                a.Number(main ? other : 1, "Tmdb", null);
                if (all) a.Number(main ? other : 1, "Imdb", null);
                await net.Poll();
                d.Play(1, 45);
                await net.Poll(3);
                check(c.Show(1) == "C=0" && b.Show(1) == "B=45", $"the open file loses all its identifiers {all}, the main one is excluded {main}: {net.Row(1)}");
            }
        // Two copies of an episode, each with its own series.
        foreach (var wrong in new[] { false, true })
        foreach (var kid in new[] { false, true })
        {
            Tape.Series open = null!;
            int main = 0, copy = 0;
            var (net, a, b, c, d) = await Four(1, s =>
            {
                open = wrong ? s.Series(("Tvdb", "8")) : s.Series();
                (main, copy) = (s.Episode(open, 3), s.Episode(s.Series(), 3, kids: true));
                if (kid) s.Join(main, copy); else s.Join(copy, main);
            });
            using var _ = net;
            var there = new[] { b, c, d }.ToDictionary(s => s, s => s.Episode(s.Series(("Tvdb", "9")), 3));
            a.Age();
            await net.Poll();
            a.Identify(open, "9");
            await net.Poll();
            a.Delete(main);
            a.Delete(copy);
            await net.Poll();
            d.Play(there[d], 45);
            await net.Poll(3);
            check(c.Show(there[c]) == "C=0" && b.Show(there[b]) == "B=45", $"the open series gets its identifiers later, wrong before {wrong}, the excluded one is the main {kid}: {b.Show(there[b])} {c.Show(there[c])}");
        }
    }

    // An account knew a title by a number that was corrected in the excluded library afterwards.
    private static async Task Corrected(Action<bool, string> check)
    {
        foreach (var another in new[] { false, true })
        {
            var (net, a, _, c, d) = await Four(2, s => { s.Kids.Add(s.Films[0].Id); s.Delete(2); });
            using var done = net;
            d.Play(1, 20);
            await net.Poll();
            a.Number(1, "Tmdb", "102");
            await net.Poll();
            a.Delete(1);
            await net.Poll();
            var link = a.Account.Links.Single(l => l.Other == c.Node);
            if (!another) a.Engine.Configure(a.User, link.Id, link.Policy with { Exclude = [Site.KidsLibrary, Guid.NewGuid()] });
            else a.Store.Update(Guid.NewGuid(), x =>
            {
                x.Applied[a.Films[0].Id] = a.Account.Applied[a.Films[0].Id];
                x.Links.Add(link with { Id = Guid.NewGuid(), Other = Guid.NewGuid() });
                return true;
            });
            await net.Poll();
            d.Play(2, 45);
            await net.Poll(3);
            check(c.Show(2) == "C=0", $"the last number is kept when {(another ? "another account excludes the library" : "the account excludes another library")}: {net.Row(2)}");
        }
    }

    // The episodes of a series that has been saved are read once, and those of all of them together.
    private static async Task Chapters(Action<bool, string> check)
    {
        var parts = new List<int>();
        var (net, a, _, c, d) = await Four(1, s =>
        {
            for (var i = 0; i < 4; i++) parts.Add(s.Episode(s.Series(), 3, kids: true));
        });
        using var done = net;
        a.Age();
        await net.Poll();
        a.Chapters = 0;
        for (var i = 0; i < 4; i++) a.Identify((Tape.Series)((MediaBrowser.Controller.Entities.TV.Episode)a.Films[parts[i] - 1]).Series, $"{i + 1}");
        for (var i = 0; i < 5; i++) a.Engine.Catalog.Remember();
        check(a.Chapters == 1, $"the episodes of four series are read at once, and only once: {a.Chapters}");
        var saved = a.Store.Excluded.Current.Titles;
        check(parts.All(p => saved[a.Films[p - 1].Id].Media.Series?.ContainsKey("Tvdb") == true), "and they have the new identifiers");
        a.Identify((Tape.Series)((MediaBrowser.Controller.Entities.TV.Episode)a.Films[parts[0] - 1]).Series, "9");
        a.Engine.Catalog.Remember();
        check(a.Chapters == 2 && a.Store.Excluded.Current.Titles[a.Films[parts[0] - 1].Id].Media.Series!["Tvdb"] == "9", "a later change is read too");
    }

    // The list itself, and what is left of an identification.
    private static void Remembered(Action<bool, string> check)
    {
        var (owner, old, next, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var film = new MediaKey("Movie", new() { ["Tmdb"] = "101", ["Imdb"] = "tt0000101" }, null, null, null, 0, "");
        var folder = Directory.CreateTempSubdirectory("sync-excluded-").FullName;
        try
        {
            var file = Path.Combine(folder, "excluded.json");
            var list = new ExcludedTitles(file);
            void Update(Guid? library, params Guid[] items) => list.Update(library is { } id ? new() { [id] = [owner] } : [],
                (_, _) => items.Select(i => (i, new[] { library!.Value }, film)), _ => [], _ => []);
            bool Has(Guid library, params Guid[] items) => list.Find(owner, [library], film.Keys(), []).Select(t => t.Item).ToHashSet().SetEquals(items);
            Update(old, first);
            Update(old, second);
            list = new(file);
            check(Has(old, first, second) && list.Knows(owner, [old]) && !list.Knows(Guid.NewGuid(), [old]), "what is added later is written too");
            list.Follow(ids => [.. ids.Select(id => id == old ? next : id)]);
            Update(old);
            check(Has(old, first, second), "a library that has another ID keeps its titles while the accounts have the old one");
            list.Follow(ids => [.. ids.Select(id => id == old ? next : id)]);
            Update(next);
            check(Has(next, first, second) && Has(old) && !list.Knows(owner, [old]), "and then only with the new one");
            // Another account excludes it too, and knew a title that was already deleted. Nobody can tell where it was.
            var (someone, third) = (Guid.NewGuid(), Guid.NewGuid());
            var deleted = film with { Ids = new() { ["Tmdb"] = "102" } };
            void Both() => list.Update(new() { [next] = [owner, someone] }, (_, _) => [], o => o == someone ? [(third, deleted)] : [], _ => []);
            bool Doubts(Guid who, Guid library) => list.Find(who, [library], deleted.Keys(), []).Any(t => t.Item == third);
            Both();
            check(Doubts(someone, next) && !Doubts(owner, next), "what one account does not know is no doubt of another");
            list = new(file);
            list.Follow(ids => [.. ids.Select(id => id == next ? old : id)]);
            check(Doubts(someone, old) && Doubts(someone, next) && !Doubts(owner, old), "also once the library has another ID");
            Update(next);
            check(!Doubts(someone, next) && Has(next, first, second), "and it ends with the exclusion of that account");
            // An antivirus or a copy may have the file open while Jellyfin starts.
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                list = new(file);
                var refused = 0;
                foreach (var use in new Action[] { () => Update(next), () => list.Knows(owner, [next]) })
                    try { use(); }
                    catch (IOException) { refused++; }
                check(refused == 2, "a list that cannot be read is not an empty one");
            }
            Update(next);
            check(Has(next, first, second), "and it is read later");
            // What it learns while the file cannot be written is not lost.
            var late = Guid.NewGuid();
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var refused = 0;
                foreach (var items in new[] { new[] { late }, [] })
                    try { Update(next, items); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused++; }
                check(refused == 2 && Has(next, first, second, late), "what is learned while the list cannot be written still counts");
            }
            Update(next);
            list = new(file);
            check(Has(next, first, second, late), "and it is written as soon as it can be");
            var text = File.ReadAllText(file);
            foreach (var bad in new[] { text.Replace("\"Ids\":{", "\"Ids\":null,\"No\":{"), text.Replace("\"Media\":{", "\"Media\":null,\"No\":{"), text.Replace("\"Doubts\":null", "\"Doubts\":[null]"), "null", "{" })
            {
                File.WriteAllText(file, bad);
                list = new(file);
                check(list.Current.Libraries.Count == 0, "a damaged list is made again");
            }
            // Another account knows more about a title than the list, but its number is an older one.
            Update(next, first);
            list.Update(new() { [next] = [owner, someone] }, (_, _) => [], o => o == someone ? [(first, film with { Ids = new() { ["Imdb"] = "tt0000101", ["Tmdb"] = "100", ["Tvdb"] = "7" } })] : [], _ => []);
            check(list.Current.Titles[first].Media.Ids is var ids && ids["Tmdb"] == "101" && ids["Tvdb"] == "7", "the list keeps the last number, and gets those that it lacked");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                try { Update(null); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Update(null);
            check(!File.Exists(file), "nothing is left when nobody excludes a library");
        }
        finally { Directory.Delete(folder, true); }

        MediaKey Film(params (string, string)[] ids) => film with { Ids = ids.ToDictionary(i => i.Item1, i => i.Item2) };
        MediaKey Part(int number, string series, params (string, string)[] ids) => new("Episode", ids.ToDictionary(i => i.Item1, i => i.Item2), new() { ["Tvdb"] = series }, 1, number, 0, "");
        bool Same(MediaKey now, MediaKey before, MediaKey expected) => now.After(before).AllKeys().ToHashSet().SetEquals(expected.AllKeys());
        check(Same(Film(("Imdb", "tt0000101")), film, film) && Same(Film(), film, film), "a title that loses identifiers is still the same");
        check(Same(Film(("Tmdb", "999")), film, Film(("Tmdb", "999"))), "but not with another one");
        check(Same(Film(("Tmdb", "999"), ("Imdb", "1")), Film(("Tmdb", "101"), ("Imdb", "1"), ("Tvdb", "5")), Film(("Tmdb", "999"), ("Imdb", "1"), ("Tvdb", "5"))), "unless they have one in common, and then the new ones count");
        check(Same(Part(3, "9"), Part(3, "9", ("Imdb", "tt1")), Part(3, "9", ("Imdb", "tt1"))), "an episode too");
        check(Same(Part(4, "9"), Part(3, "9", ("Imdb", "tt1")), Part(4, "9")) && Same(Part(3, "10"), Part(3, "9", ("Imdb", "tt1")), Part(3, "10")), "but not with another number or series");
    }

    // B chooses what C did before A, which is between both, has asked them.
    private static async Task Chosen(Action<bool, string> check)
    {
        foreach (var off in new[] { false, true })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            await net.Link(a, c, new(Relay: false));
            await net.Poll();
            await Task.Delay(20);
            c.Play(1, 40);
            b.Play(1, 30);
            await b.Poll();
            await b.Choose(1, p => p.Origin == c.Node);
            if (off)
            {
                c.Online = false;
                await a.Poll();
                c.Online = true;
            }
            await net.Poll(3);
            check(c.Account.Applied.Values.Any(p => p.Origin == b.Node), $"C knows that its event was chosen, off {off}");
            c.Play(1, 50);
            await net.Poll(3);
            check(net.Row(1) == "A=50 B=50 C=50", $"a choice about what this server had not seen is no question, off {off}: {net.Row(1)}");
        }
    }
}
