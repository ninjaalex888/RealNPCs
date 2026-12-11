// Tests for Core/FluctlightMemory.cs, Core/Engine.Fluctlight.cs and the two settings. A plain runner (no test framework to install):
// dotnet run --project tests/fluctlight/FluctlightTests. With FLUCT_BRIDGE_URL set (tests/fluctlight/run.sh does it) the last
// group also runs against the real bridge and a real FluctlightDB brain.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using EnrageWestworld.Core;

namespace FluctlightTests
{
    /// A bridge that isn't one: records what was posted, answers from a script, can be told to fail.
    sealed class FakeNet : IFluctTransport
    {
        public readonly List<KeyValuePair<string, string>> Posts = new List<KeyValuePair<string, string>>();
        public Func<string, string, string> Reply = (path, json) => path == "/recall" ? "{\"memories\":[]}" : path == "/remember" ? "{\"stored\":1,\"duplicates\":0,\"rejected\":0}" : "{}";
        public bool Down;

        public string Post(string path, string json, int timeoutMs)
        {
            Posts.Add(new KeyValuePair<string, string>(path, json));
            if (Down)
                throw new WebException("refused");
            return Reply(path, json);
        }

        public int Count(string path) { return Posts.Count(p => p.Key == path); }
    }

    static class T
    {
        static int _failed, _ran;

        static void Check(string name, Action a)
        {
            _ran++;
            try { a(); Console.WriteLine("ok    " + name); }
            catch (Exception ex) { _failed++; Console.WriteLine("FAIL  " + name + ": " + ex.Message); }
        }

        static void Is(bool c, string why) { if (!c) throw new Exception(why); }
        static void Eq<X>(X want, X got, string what) { if (!EqualityComparer<X>.Default.Equals(want, got)) throw new Exception(what + ": wanted " + want + ", got " + got); }

        static MindMemory Mem(string kind, string sub, long at, params string[] names)
        {
            return new MindMemory { Kind = kind, Sub = sub, At = at, How = "saw", Names = names.ToList(), Town = "Valentine", Strength = 60, Feel = -1 };
        }

        static Store StoreWith(long now, params PersonState[] people)
        {
            var s = new Store { LastGameMin = now };
            foreach (PersonState p in people)
                s.People[p.Id] = p;
            return s;
        }

        static PersonState Person(string id, params MindMemory[] ms)
        {
            var p = new PersonState { Id = id, Name = id };
            p.Mind.AddRange(ms);
            return p;
        }

        static FluctlightLink Link(FakeNet net, Func<int> clock, List<string> log = null)
        {
            return new FluctlightLink("http://127.0.0.1:8793", log == null ? (Action<string>)null : log.Add, net, clock, false);
        }

        static string Env(string k) { return Environment.GetEnvironmentVariable(k); }

        static int Main()
        {
            // ---- the words and the pure parts ----
            Check("Fnv is the known FNV-1a and never negative", () =>
            {
                Eq(2166136261L, FluctlightMemory.Fnv(""), "empty");
                Eq(3826002220L, FluctlightMemory.Fnv("a"), "a");   // FNV-1a 32-bit of "a" is 0xE40C292C
                Is(FluctlightMemory.Fnv("zzzz") >= 0, "positive");
            });
            Check("a memory's hash is per person, per memory, and the same each run", () =>
            {
                MindMemory m = Mem("blows", "brawl", 100, "Earl");
                Eq(FluctlightMemory.HashOf("abe", m), FluctlightMemory.HashOf("abe", Mem("blows", "brawl", 100, "Earl")), "same");
                Is(FluctlightMemory.HashOf("abe", m) != FluctlightMemory.HashOf("bess", m), "other person");
                Is(FluctlightMemory.HashOf("abe", m) != FluctlightMemory.HashOf("abe", Mem("blows", "brawl", 101, "Earl")), "other time");
                m.Key = "brawl:1";
                Eq(FluctlightMemory.HashOf("abe", m), FluctlightMemory.HashOf("abe", new MindMemory { Key = "brawl:1", At = 5 }), "a Key is the identity");
                Eq(0L, FluctlightMemory.HashOf("abe", null), "null");
            });
            Check("TextOf says what happened in plain words, no ids", () =>
            {
                var m = Mem("blows", "brawl", 100, "Earl", "Hollis");
                m.Place = "saloon";
                m.Who = new List<string> { "folk:secret-id-1", "folk:secret-id-2" };
                string t = FluctlightMemory.TextOf(m);
                Eq("brawl involving Earl and Hollis in Valentine, at the saloon; they saw it; it troubled them", t, "text");
                Is(!t.Contains("secret-id"), "no ids");
                var told = new MindMemory { Kind = "deed:theft", From = "folk:x", How = "heard", Feel = -2 };
                Eq("deed theft involving somebody; they heard of it from someone; it angered or frightened them", FluctlightMemory.TextOf(told), "told");
                Is(FluctlightMemory.TextOf(new MindMemory()) == null && FluctlightMemory.TextOf(null) == null, "nothing to say");
            });
            Check("Cue: names and places, never 'you' or a bare town", () =>
            {
                var r = new LanguageRequest { About = "Earl", Place = "saloon", Town = "Valentine" };
                r.Near.Add("Hollis");
                r.Near.Add("Earl");
                Eq("Earl Hollis saloon Valentine", FluctlightMemory.Cue(r), "cue");
                Eq("Hollis saloon Valentine", FluctlightMemory.Cue(new LanguageRequest { About = "you", Place = "saloon", Town = "Valentine", Near = { "Hollis" } }), "you left out");
                Is(FluctlightMemory.Cue(new LanguageRequest { Town = "Valentine" }) == null, "a town alone matches everything");
                Is(FluctlightMemory.Cue(new LanguageRequest { About = "a stranger", Town = "Valentine" }) == null, "a stranger is no name");
                Is(FluctlightMemory.Cue(null) == null, "null");
            });
            Check("LineOf: how long ago, in words", () =>
            {
                var f = new FluctFound { Text = "a brawl involving Earl.", At = 1000 };
                Eq("a brawl involving Earl, just now", FluctlightMemory.LineOf(f, 1050), "now");
                Eq("a brawl involving Earl, 3 hours ago", FluctlightMemory.LineOf(f, 1000 + 190), "hours");
                Eq("a brawl involving Earl, yesterday", FluctlightMemory.LineOf(f, 1000 + 1500), "yesterday");
                Eq("a brawl involving Earl, 40 days ago", FluctlightMemory.LineOf(f, 1000 + 40 * 1440), "days");
                Eq("a brawl involving Earl", FluctlightMemory.LineOf(new FluctFound { Text = "a brawl involving Earl", At = 0 }, 5000), "unknown time");
                Is(FluctlightMemory.LineOf(new FluctFound { Text = "  " }, 1) == null, "blank");
            });
            Check("Merge: the best one they no longer hold goes in the second place", () =>
            {
                var r = new LanguageRequest();
                r.Memories.Add("strong one");
                r.Memories.Add("second one");
                var found = new List<FluctFound>
                {
                    new FluctFound { Text = "held already", H = 1, Score = 1.9, At = 10 },
                    new FluctFound { Text = "faint", H = 2, Score = 0.3, At = 10 },
                    new FluctFound { Text = "old brawl involving Earl", H = 3, Score = 1.2, At = 10 },
                    new FluctFound { Text = "weaker old thing", H = 4, Score = 0.8, At = 10 }
                };
                Is(FluctlightMemory.Merge(r, found, new HashSet<long> { 1 }, 20), "merged");
                Eq(2, r.Memories.Count, "still two");
                Eq("strong one", r.Memories[0], "the strongest stays");
                Eq("old brawl involving Earl, just now", r.Memories[1], "the archive's");
            });
            Check("Merge: nothing to add leaves the request as it was", () =>
            {
                var r = new LanguageRequest();
                r.Memories.Add("only one");
                Is(!FluctlightMemory.Merge(r, null, null, 1), "null");
                Is(!FluctlightMemory.Merge(r, new List<FluctFound>(), null, 1), "empty");
                Is(!FluctlightMemory.Merge(r, new List<FluctFound> { new FluctFound { Text = "x", H = 1, Score = 5 } }, new HashSet<long> { 1 }, 1), "held");
                Is(!FluctlightMemory.Merge(r, new List<FluctFound> { new FluctFound { Text = "x", H = 1, Score = 0.1 } }, null, 1), "faint");
                Eq(1, r.Memories.Count, "untouched");
                Is(FluctlightMemory.Merge(r, new List<FluctFound> { new FluctFound { Text = "x", H = 1, Score = 1 } }, null, 1) && r.Memories.Count == 2, "a free place is used");
                Is(!FluctlightMemory.Merge(r, new List<FluctFound> { new FluctFound { Text = "x", H = 1, Score = 1 } }, null, 1), "the same line twice");
            });
            Check("only an address on this PC is used", () =>
            {
                Is(FluctlightMemory.IsLocal("http://127.0.0.1:8793") && FluctlightMemory.IsLocal("http://localhost:1") && FluctlightMemory.IsLocal("http://[::1]:8793"), "local");
                Is(!FluctlightMemory.IsLocal("http://192.168.1.5:8793") && !FluctlightMemory.IsLocal("https://example.com") && !FluctlightMemory.IsLocal("https://127.0.0.1:1") &&
                   !FluctlightMemory.IsLocal("http://127.0.0.1.evil.example") && !FluctlightMemory.IsLocal("") && !FluctlightMemory.IsLocal(null) && !FluctlightMemory.IsLocal("not a url"), "not local");
            });

            // ---- the link, with a fake bridge and a clock ----
            Check("Pulse queues what people hold, once, a few seconds apart, and sends it in a batch", () =>
            {
                int now = 0;
                var net = new FakeNet();
                var link = Link(net, () => now);
                var store = StoreWith(5000, Person("abe", Mem("blows", "brawl", 4000, "Earl")), Person("bess", Mem("theft", "pickpocket", 4100, "Hollis"), new MindMemory { Kind = "warmth", Sub = "toast", At = 9999, DueAt = 99999 }));
                link.Pulse(store, now);
                Eq(2, link.Queued, "two known memories (the one word hasn't reached is left)");
                now += 1000;
                link.Pulse(store, now);
                Eq(2, link.Queued, "not again within the sweep time");
                now += 5000;
                link.Pulse(store, now);
                Eq(2, link.Queued, "not again at all: it's sent");
                Is(link.Work(), "work was done");
                Eq(1, net.Count("/remember"), "one batch");
                string body = net.Posts[0].Value;
                Is(body.Contains("\"person\":\"abe\"") && body.Contains("brawl involving Earl in Valentine") && body.Contains("\"person\":\"bess\""), "the batch: " + body);
                Is(!body.Contains("folk:"), "no ids but the person's");
                Is(!link.Work(), "then nothing to do");
                Eq(1, link.Stored, "the bridge's count is kept");
            });
            Check("a big save is sent a few hundred at a time", () =>
            {
                int now = 0;
                var net = new FakeNet();
                var link = Link(net, () => now);
                var ps = new List<PersonState>();
                for (int i = 0; i < 100; i++)
                    ps.Add(Person("p" + i, Mem("blows", "brawl", i, "A" + i), Mem("theft", "snatch", i, "B" + i), Mem("warmth", "toast", i, "C" + i), Mem("quarrel", "argue", i, "D" + i)));
                var store = StoreWith(5000, ps.ToArray());
                link.Pulse(store, now);
                Eq(FluctlightLink.PerSweep, link.Queued, "first sweep stops at the cap");
                now += 4000;
                link.Pulse(store, now);
                Eq(400, link.Queued, "the rest at the next");
                int n = 0;
                while (link.Work()) n++;
                Eq(8, n, "400 in batches of 50");
            });
            Check("a failed batch isn't lost, and the bridge is left alone for a minute after three failures, told once", () =>
            {
                int now = 0;
                var net = new FakeNet { Down = true };
                var log = new List<string>();
                var link = Link(net, () => now, log);
                link.Pulse(StoreWith(5000, Person("abe", Mem("blows", "brawl", 4000, "Earl"))), now);
                for (int i = 0; i < 3; i++) link.Work();
                Eq(3, net.Posts.Count, "three tries");
                Is(!link.Work(), "then left alone");
                Eq(3, net.Posts.Count, "no fourth while it's down");
                Eq(1, log.Count(l => l.Contains("nothing answers")), "told once: " + string.Join(" / ", log));
                Is(link.Status().Contains("not answering") && link.Status().Contains("1 waiting"), "status: " + link.Status());
                now += FluctlightLink.DownMs + 1;
                net.Down = false;
                Is(link.Work(), "tried again after the minute");
                Is(log.Any(l => l.Contains("answering again")), "and told it's back");
                Eq(0, link.Failed - 3, "no more failures");
                Is(net.Posts.Last().Value.Contains("brawl involving Earl"), "the same memory was sent");
            });
            Check("a new game day asks the archive to sleep, once", () =>
            {
                int now = 0;
                var net = new FakeNet();
                var link = Link(net, () => now);
                var store = StoreWith(1000, Person("abe", Mem("blows", "brawl", 900, "Earl")));
                link.Pulse(store, now);
                while (link.Work()) { }
                Eq(0, net.Count("/sleep"), "not on the first day");
                now += 5000;
                store.LastGameMin = 1000 + 1440;
                link.Pulse(store, now);
                while (link.Work()) { }
                Eq(1, net.Count("/sleep"), "asked to sleep at the new day");
                now += 5000;
                link.Pulse(store, now);
                while (link.Work()) { }
                Eq(1, net.Count("/sleep"), "once");
            });
            Check("Enrich: the first ask has nothing, the answer comes, the next thought has the memory; stale answers are asked again", () =>
            {
                int now = 0;
                var net = new FakeNet();
                net.Reply = (path, json) => path == "/recall"
                    ? "{\"memories\":[{\"text\":\"brawl involving Earl and Hollis in Valentine\",\"kind\":\"blows\",\"at\":100,\"h\":777,\"score\":1.5},{\"text\":\"held one\",\"kind\":\"x\",\"at\":1,\"h\":" + FluctlightMemory.HashOf("abe", Mem("a", "b", 1, "Z")) + ",\"score\":1.9}]}"
                    : "{\"stored\":0,\"duplicates\":0}";
                var link = Link(net, () => now);
                var abe = Person("abe", Mem("a", "b", 1, "Z"));
                Func<LanguageRequest> req = () => new LanguageRequest { About = "Earl", Place = "saloon", Town = "Valentine" };
                var r1 = req();
                Is(!link.Enrich(r1, "abe", abe, now, 1100), "first time: nothing yet");
                Eq(0, net.Posts.Count, "Enrich posts nothing itself: the worker does");
                Is(link.Work(), "the worker looks it up");
                Is(net.Posts[0].Key == "/recall" && net.Posts[0].Value.Contains("\"cue\":\"Earl saloon Valentine\"") && net.Posts[0].Value.Contains("\"person\":\"abe\""), "asked: " + net.Posts[0].Value);
                var r2 = req();
                Is(link.Enrich(r2, "abe", abe, now, 1100), "now it's in");
                Eq(1, r2.Memories.Count, "one line");
                Eq("brawl involving Earl and Hollis in Valentine, 16 hours ago", r2.Memories[0], "the archive's, not the one they still hold");
                Eq(1, link.Used, "counted");
                Eq(false, link.Work(), "fresh answers aren't asked again");
                now += FluctlightLink.FreshMs + 1;
                var r3 = req();
                Is(link.Enrich(r3, "abe", abe, now, 1100), "the old answer still serves");
                Is(link.Work(), "while a new one is asked for");
                Eq(2, net.Count("/recall"), "asked again once");
            });
            Check("Enrich without a person, a cue or a bridge changes nothing", () =>
            {
                int now = 0;
                var net = new FakeNet { Down = true };
                var link = Link(net, () => now);
                var r = new LanguageRequest { Town = "Valentine" };
                Is(!link.Enrich(r, "abe", null, now, 1) && !link.Enrich(null, "abe", null, now, 1) && !link.Enrich(new LanguageRequest { Place = "saloon" }, null, null, now, 1), "nothing to go on");
                Eq(0, link.Work() ? 1 : 0, "nothing queued");
                var r2 = new LanguageRequest { Place = "saloon" };
                Is(!link.Enrich(r2, "abe", null, now, 1), "no answer yet");
                for (int i = 0; i < 3; i++)
                {
                    link.Enrich(new LanguageRequest { Place = "place" + i }, "abe", null, now, 1);   // each lookup fails: three in all
                    link.Work();
                }
                Is(!link.Enrich(r2, "abe", null, now, 1), "bridge down: still nothing, and no exception");
                Eq(0, r2.Memories.Count, "request untouched");
                int before = net.Posts.Count;
                link.Enrich(new LanguageRequest { Place = "church" }, "abe", null, now, 1);
                Is(!link.Work(), "a bridge that's down isn't asked for lookups");
                Eq(before, net.Posts.Count, "no post while down");
            });

            // ---- settings and the engine ----
            Check("settings: off as it comes, written to the ini, read back, loopback kept", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "realnpcs-fluct-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string ini = Path.Combine(dir, "RealNPCs.ini");
                var log = new List<string>();
                Settings s = Settings.Load(ini, log.Add);   // no file: written with the defaults
                Is(!s.FluctlightMemory, "off by default");
                Eq("http://127.0.0.1:8793", s.FluctlightUrl, "default url");
                Eq(Settings.CurrentVersion, s.SettingsVersion, "version");
                string text = File.ReadAllText(ini);
                Is(text.Contains("FluctlightMemory = false") && text.Contains("FluctlightUrl = http://127.0.0.1:8793"), "both keys are in the ini");
                File.WriteAllText(ini, text.Replace("FluctlightMemory = false", "FluctlightMemory = true").Replace("FluctlightUrl = http://127.0.0.1:8793", "FluctlightUrl = http://localhost:9000/"));
                Settings s2 = Settings.Load(ini, log.Add);
                Is(s2.FluctlightMemory, "on when asked");
                Eq("http://localhost:9000", s2.FluctlightUrl, "trailing slash trimmed");
                Directory.Delete(dir, true);
            });
            Check("settings: an ini from before this setting loads with it off and says it's new", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "realnpcs-fluct-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string ini = Path.Combine(dir, "RealNPCs.ini");
                Settings.Load(ini, null);
                string text = File.ReadAllText(ini);
                string old = string.Join("\n", text.Split('\n').Where(l => !l.StartsWith("Fluctlight"))).Replace("SettingsVersion = " + Settings.CurrentVersion, "SettingsVersion = 483");
                Is(!old.Contains("Fluctlight") && old.Contains("SettingsVersion = 483"), "made an old ini");
                File.WriteAllText(ini, old);
                var log = new List<string>();
                Settings s = Settings.Load(ini, log.Add);
                Is(!s.FluctlightMemory && s.FluctlightUrl == "http://127.0.0.1:8793", "defaults");
                Is(log.Any(l => l.Contains("FluctlightMemory (off)")), "the notice: " + string.Join(" / ", log.Take(3)));
                Is(File.ReadAllText(ini).Contains("FluctlightMemory = false"), "the key is written into the player's ini");
                Directory.Delete(dir, true);
            });
            Check("engine: off makes no link; on makes one for this PC only", () =>
            {
                var log = new List<string>();
                var cfg = new Settings();
                var eng = new Engine(new Store(), PlayerRef.For(false), cfg, 1) { Log = log.Add };
                Is(eng.Fluct == null && eng.FluctStatus() == null, "off");
                cfg.FluctlightMemory = true;
                cfg.FluctlightUrl = "http://example.com:8793";
                Is(eng.Fluct == null && eng.Fluct == null, "a remote address is refused");
                Eq(1, log.Count(l => l.Contains("isn't an address on this PC")), "told once");
                cfg.FluctlightUrl = "http://127.0.0.1:8793";
                FluctlightLink l1 = eng.Fluct;
                Is(l1 != null && ReferenceEquals(l1, eng.Fluct), "one link, kept");
                Is(eng.FluctStatus().Contains("not heard from yet"), "status");
                cfg.FluctlightMemory = false;
                Is(eng.Fluct == null, "off again");
            });
            Check("engine: with it off a thought's request is exactly what it was", () =>
            {
                Func<bool, List<string>> memories = on =>
                {
                    var cfg = new Settings { FluctlightMemory = on, Language = true };
                    var eng = new Engine(new Store { LastGameMin = 5000 }, PlayerRef.For(false), cfg, 1) { Log = delegate { } };
                    var p = new Person { Id = "abe", Name = "Abe Tull" };
                    var st = new PersonState { Id = "abe", Name = "Abe Tull" };
                    st.Mind.Add(Mem("blows", "brawl", 4000, "Earl"));
                    eng.Store.People["abe"] = st;
                    LanguageRequest r = eng.LanguageRequestFor(p, Traits.Of(new TraitSource()), new NeedState(), new List<Concern>(), new[] { "Earl" }, "Valentine", "saloon", 20, 1899, null, null);
                    return r.Memories;
                };
                List<string> off = memories(false);
                Is(off.Count >= 0, "built a request");
                // on, with no bridge answering at all (nothing listens on port 9): the request is the same and the call returns at once
                var cfg2 = new Settings { FluctlightMemory = true, FluctlightUrl = "http://127.0.0.1:9", Language = true };
                var eng2 = new Engine(new Store { LastGameMin = 5000 }, PlayerRef.For(false), cfg2, 1) { Log = delegate { } };
                var st2 = new PersonState { Id = "abe", Name = "Abe Tull" };
                st2.Mind.Add(Mem("blows", "brawl", 4000, "Earl"));
                eng2.Store.People["abe"] = st2;
                var t0 = DateTime.UtcNow;
                LanguageRequest r2 = eng2.LanguageRequestFor(new Person { Id = "abe", Name = "Abe Tull" }, Traits.Of(new TraitSource()), new NeedState(), new List<Concern>(), new[] { "Earl" }, "Valentine", "saloon", 20, 1899, null, null);
                Is((DateTime.UtcNow - t0).TotalMilliseconds < 1000, "never waits on the bridge");
                Eq(string.Join("|", off), string.Join("|", r2.Memories), "same memories with no bridge");
            });

            // ---- against the real bridge and a real FluctlightDB brain ----
            string url = Env("FLUCT_BRIDGE_URL");
            if (url == null)
                Console.WriteLine("skip  real-bridge tests (FLUCT_BRIDGE_URL not set; tests/fluctlight/run.sh sets it)");
            else
            {
                Check("real bridge: memories past the twelve are kept, and come back for the moment they fit", () =>
                {
                    string who = "e2e-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var log = new List<string>();
                    var link = new FluctlightLink(url, log.Add);   // the real thing: HTTP, its own thread
                    var st = Person(who);
                    var store = StoreWith(100000, st);
                    int now = Environment.TickCount;
                    // fourteen memories, noted the way the game notes them: the cap of twelve drops the two weakest
                    string[] towns = { "Valentine", "Rhodes", "Strawberry", "Annesburg", "Blackwater", "Armadillo", "Saint Denis" };
                    var victims = new List<MindMemory>();
                    for (int i = 0; i < 14; i++)
                    {
                        var m = new MindMemory { Kind = "blows", Sub = "brawl", How = "saw", Names = new List<string> { "Fenwick" + i, "Ottoline" + i }, Town = towns[i % towns.Length], At = 90000 + i * 10, Strength = i < 2 ? 5 : 60 + i, Feel = -1 };
                        Minds.Note(st.Mind, m, 100000);
                        link.Pulse(store, now);
                        now += FluctlightLink.SweepMs + 1;
                    }
                    Eq(Minds.Max, st.Mind.Count, "the person holds twelve");
                    var gone = new[] { "Fenwick0", "Fenwick1" }.Where(n => !st.Mind.Any(m => m.Names.Contains(n))).ToList();
                    Eq(2, gone.Count, "the two weakest went");
                    // wait for the worker to deliver
                    var until = DateTime.UtcNow.AddSeconds(30);
                    while (DateTime.UtcNow < until && link.Stored + link.Duplicates < 14) Thread.Sleep(50);
                    Eq(14, link.Stored + link.Duplicates, "all fourteen reached the archive: " + link.Status());
                    // a moment that calls one of the lost ones: Fenwick0 is in sight
                    var req = new LanguageRequest { Place = "street", Town = "Valentine", About = "Fenwick0" };
                    link.Enrich(req, who, st, now, 100000);
                    until = DateTime.UtcNow.AddSeconds(15);
                    bool got = false;
                    var r2 = new LanguageRequest();
                    while (DateTime.UtcNow < until && !got)
                    {
                        r2 = new LanguageRequest { Place = "street", Town = "Valentine", About = "Fenwick0" };
                        got = link.Enrich(r2, who, st, now, 100000);
                        if (!got) Thread.Sleep(50);
                    }
                    Is(got, "the archive answered: " + link.Status());
                    Is(r2.Memories[0].Contains("Fenwick0") && r2.Memories[0].Contains("Ottoline0"), "it's the lost memory: " + r2.Memories[0]);
                    Is(r2.Memories[0].Contains("days ago"), "with when: " + r2.Memories[0]);
                    // another person's archive isn't theirs
                    var other = new LanguageRequest { Place = "street", Town = "Valentine", About = "Fenwick0" };
                    link.Enrich(other, "someone-else-" + who, null, now, 100000);
                    Thread.Sleep(1500);
                    Is(!link.Enrich(new LanguageRequest { Place = "street", Town = "Valentine", About = "Fenwick0" }, "someone-else-" + who, null, now, 100000), "no one else's mind is read");
                    Is(log.Any(l => l.Contains("the bridge answered")), "logged the first contact once");
                });
                Check("real bridge: sent again by a later session, it's stored once", () =>
                {
                    string who = "e2e-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var st = Person(who, Mem("blows", "brawl", 4000, "Gideon"));
                    var store = StoreWith(5000, st);
                    for (int session = 0; session < 2; session++)
                    {
                        var link = new FluctlightLink(url, null);
                        link.Pulse(store, 0);
                        var until = DateTime.UtcNow.AddSeconds(30);
                        while (DateTime.UtcNow < until && link.Stored + link.Duplicates < 1) Thread.Sleep(50);
                        Eq(session == 0 ? 1 : 0, link.Stored, "stored in session " + session);
                        Eq(session == 0 ? 0 : 1, link.Duplicates, "duplicates in session " + session);
                    }
                });
            }

            Console.WriteLine();
            Console.WriteLine(_ran - _failed + "/" + _ran + " passed");
            return _failed == 0 ? 0 : 1;
        }
    }
}
