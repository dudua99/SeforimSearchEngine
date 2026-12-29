using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using KitveiHakodesh.Search;
using KitveiHakodesh.SeforimDbReading.FullTextSearch;
using KitveiHakodesh.SeforimDbReading.SeforimDbFullTextSearch;

namespace SeforimSearch.Demo
{
    /// <summary>Reproductions: each test states the documented behaviour; a failure is the finding.</summary>
    internal static class Review2
    {
        private const int N = 1500;

        private static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        private static string Copy(string db, string dir, string name)
        {
            string copy = Path.Combine(dir, name + ".db");
            File.Copy(db, copy, true);
            Sql(copy, "ALTER TABLE book ADD COLUMN contentHash INTEGER; UPDATE book SET contentHash = id * 1000;");
            return copy;
        }

        private static void Sql(string db, string sql)
        {
            using var c = new SqliteConnection($"Data Source={db};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static SeforimDbFtsEngine Built(string db, string dir, string name)
        {
            var e = new SeforimDbFtsEngine(Path.Combine(dir, name + "-index"), new SeforimDbSqliteDataSource(db));
            e.Index.BuildLines(linesPerCommit: 500, heapBytes: 60_000_000);
            return e;
        }

        private static void WaitIdle(SeforimDbFtsIndexCoordinator c)
        {
            var until = DateTime.UtcNow.AddMinutes(2);
            while (c.IsBusy || !c.Status().IsReady)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("still busy");
                Thread.Sleep(20);
            }
        }

        public static void Find(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-find");
            using var engine = Built(db, dir, "r-find");
            Sql(db, "DELETE FROM line WHERE bookId = 2; DELETE FROM book WHERE id = 2;");
            string got = "not asked";
            engine.Index.UpdateChangedBooks(default, line =>
            {
                if (!line.Contains("1 / 1 books")) return;
                engine.InvalidateBookPositions();
                var found = engine.SubstringCandidates("eta", new[] { (1, 0, 10) });
                got = found == null ? "declined" : string.Join(",", found.Select(c => c.LineIndex));
            });
            engine.Index.WaitBackgroundMerge();
            Console.WriteLine("REPRO c1a lines=[" + got + "]");
            Check(got == "declined" || got == "0,3,6,9", "in-book find before the repack: [" + got + "]");
        }

        public static void Resume(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-resume");
            using var engine = Built(db, dir, "r-resume");
            Sql(db, string.Concat(Enumerable.Range(0, 3).Select(i => $"INSERT INTO line (id, bookId, lineIndex, content, heRef) VALUES ({9001 + i}, 2, {N + i}, 'psi', '');"))
                    + "UPDATE book SET contentHash = 2001 WHERE id = 2;");
            long first = -1, asked = 0;
            engine.Index.UpdateChangedBooks(default, line =>
            {
                if (!line.Contains("1 / 1 books")) return;
                asked++;
                engine.InvalidateBookPositions();
                long after = engine.PositionOfLine(1)!.Value;
                foreach (var batch in new SeforimDbFtsSearcher().SearchInBatches(engine, "beta", int.MaxValue, false, 8, null, new FtsTermTable(), afterPosition: after))
                    foreach (var hit in batch.Hits) if (first < 0) first = hit.LineId;
            });
            engine.Index.WaitBackgroundMerge();
            Console.WriteLine($"REPRO c1b asked={asked} first hit after line 1 = line {first}");
            Check(first == 4, "the first hit after line 1 is line " + first + ", not 4");
        }

        public static void ChangeWhileUpdating(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-change");
            SeforimDbFtsIndexCoordinator? c = null;
            bool? second = null;
            c = new SeforimDbFtsIndexCoordinator(new SeforimDbSqliteDataSource(db), Path.Combine(dir, "r-change-index"), false, (_, msg, _) =>
            {
                if (second != null || !msg.Contains("per-book update: 1 changed")) return;
                Sql(db, $"INSERT INTO line (id, bookId, lineIndex, content, heRef) VALUES (900002, 2, {N}, 'sigma', ''); UPDATE book SET contentHash = 2001 WHERE id = 2;");
                second = c!.RebuildIfDbChanged();
            });
            c.Status();
            WaitIdle(c);
            Sql(db, $"INSERT INTO line (id, bookId, lineIndex, content, heRef) VALUES (900001, 1, {N}, 'omega', ''); UPDATE book SET contentHash = 1001 WHERE id = 1;");
            Check(c.RebuildIfDbChanged(), "the first change starts an update");
            WaitIdle(c);
            Thread.Sleep(3000);
            WaitIdle(c);
            bool again = c.RebuildIfDbChanged();
            int omega = c.Search("omega", 0, int.MaxValue, false, 8).Results.Count, sigma = c.Search("sigma", 0, int.MaxValue, false, 8).Results.Count;
            Console.WriteLine($"REPRO c2 second call={second} omega={omega} sigma={sigma} ready={c.Status().IsReady}, a third call would start work: {again}");
            c.Shutdown();
            Check(omega == 1 && sigma == 1, $"omega {omega}, sigma {sigma}");
        }

        public static void CancelledSnippets(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-cancel");
            using var engine = Built(db, dir, "r-cancel");
            var c = new SeforimDbFtsIndexCoordinator(engine);
            using var cts = new CancellationTokenSource();
            var held = new List<FtsHit>();
            try
            {
                c.StreamSearch("beta", int.MaxValue, false, 8, f =>
                {
                    held.AddRange(f.Results);
                    if (held.Count > 0) cts.Cancel();
                    return Task.CompletedTask;
                }, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            int pending = held.Count(h => h.IsPending);
            var cache = new FtsSnippetTextCache((ids, shorts) => Task.FromResult(c.SnippetTexts(ids, shorts)));
            string outcome = "finished";
            for (int i = 0; i < 2; i++)
                try { cache.EnsureFinished(held).GetAwaiter().GetResult(); outcome = "finished"; }
                catch (OperationCanceledException) { outcome = "OperationCanceledException"; }
            Console.WriteLine($"REPRO c3 held={held.Count} pending={pending} {outcome}, still pending={held.Count(h => h.IsPending)}");
            Check(pending > 0, "no pending rows: nothing tested");
            Check(outcome == "finished" && held.All(h => !h.IsPending), outcome);
        }

        public static void BusyWhileMerging(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-busy");
            // 60,000 more lines, so the repack takes a while
            Sql(db, "WITH RECURSIVE k(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM k WHERE i < 59999) " +
                    $"INSERT INTO line (id, bookId, lineIndex, content, heRef) SELECT 100000 + i, 1, {N} + i, 'alpha beta gamma delta w' || i, '' FROM k;");
            string index = Path.Combine(dir, "r-busy-index");
            var c = new SeforimDbFtsIndexCoordinator(new SeforimDbSqliteDataSource(db), index, false, (_, _, _) => { });
            c.Status();
            WaitIdle(c);
            Sql(db, $"INSERT INTO line (id, bookId, lineIndex, content, heRef) VALUES (900001, 2, {N}, 'psi', ''); UPDATE book SET contentHash = 2001 WHERE id = 2;");
            Check(c.RebuildIfDbChanged(), "the change starts an update");
            string merge = Path.Combine(index, "background_merge.json");
            while (c.IsBusy) Thread.Sleep(1);
            bool running = File.Exists(merge);
            bool released = running && c.ReleaseIdleResources();
            Thread.Sleep(200);
            bool left = File.Exists(merge);
            Console.WriteLine($"REPRO c4 merge recorded while IsBusy=false: {running}, released={released}, merge left unfinished={left}");
            c.Shutdown();
            Check(running, "the merge had already ended: nothing tested");
            Check(!released, "released while the merge ran");
        }

        public static void FailedRead(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-read");
            using var engine = Built(db, dir, "r-read");
            var c = new SeforimDbFtsIndexCoordinator(engine);
            var hits = new List<FtsHit>();
            c.StreamSearch("beta", int.MaxValue, false, 8, f => { hits.AddRange(f.Results); return Task.CompletedTask; }, CancellationToken.None).GetAwaiter().GetResult();
            bool fail = true;
            var cache = new FtsSnippetTextCache((ids, shorts) => Task.FromResult(fail ? new List<FtsSnippetText>() : c.SnippetTexts(ids, shorts)));
            Check(hits[600].IsPending, "row 600 is not pending: nothing tested");
            cache.EnsureAround(hits, 600, 30).GetAwaiter().GetResult();
            fail = false;
            cache.EnsureAround(hits, 600, 30).GetAwaiter().GetResult();
            int text = cache.TextOf(hits[600].LineId, false)?.Text?.Length ?? 0;
            Console.WriteLine($"REPRO c5 text length={text} marks={hits[600].SnippetMarks?.Length ?? 0}");
            Check(hits[600].SnippetMarks is { Length: > 0 }, "no marks after the text was read");
        }

        public static void ExternalIndex(string fixture, string dir)
        {
            string db = Copy(fixture, dir, "r-ext");
            Built(db, dir, "r-ext").Dispose();
            string index = Path.Combine(dir, "r-ext-index");
            File.WriteAllText(Path.Combine(index, "meta.json"), "{");
            var c = new SeforimDbFtsIndexCoordinator(new SeforimDbSqliteDataSource(db), index, true, (_, _, _) => { });
            string outcome;
            try { outcome = "Failed=" + c.Status().Failed; }
            catch (Exception e) { outcome = "throws " + e.GetType().Name; }
            Console.WriteLine("REPRO c6 " + outcome);
            Check(outcome == "Failed=True", outcome);
        }

        public static void ReloadUserIndex(string fixture, string dir)
        {
            string at = Path.Combine(dir, "r-user");
            using var one = UserSpaceIndex.Create(at);
            using var two = UserSpaceIndex.Open(at);
            using (var w = two.OpenWriter(50_000_000, 1))
            {
                w.PutDocument("c:/new.txt", "s1", new[] { new UserDocumentLine("alpha", 1) });
                w.Commit();
            }
            one.Index.ReloadIfChanged();
            using var s = one.Index.Search(new SearchOptions(FtsQuerySyntax.Terms("alpha")));
            var ids = s.AllHits().Select(h => h.LineId).ToList();
            var sources = one.LineSources(ids);
            Console.WriteLine($"REPRO c7 hits={ids.Count} known={sources.Count(x => x != null)}");
            Check(ids.Count == 1 && sources[0] != null, "the hit has no document");
        }
    }
}
