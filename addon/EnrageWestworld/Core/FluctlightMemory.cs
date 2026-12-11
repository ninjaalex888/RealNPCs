// An archive of what people remember, in FluctlightDB, and a lookup of it for the model's thoughts ([Mind] FluctlightMemory,
// off as it comes; fluctlight/ in the repo has the bridge it talks to). Optional: with it off nothing here runs, no thread is
// started and nothing is written anywhere.
//
// What it's for. A person keeps twelve memories (Minds.Max) and the weakest goes. With this on, every memory a person holds is
// also written to a FluctlightDB brain on this PC, so the ones that go are kept; and when a request to the AI model is built for someone
// (Engine.LanguageRequestFor: their thoughts, choices, Talk answers), the one memory in that archive that best matches the moment
// (whom they have in sight, whom it's about, where they are) is looked up and put among what they remember (Language.Describe's
// "Remembers:" lines, two at most, so the prompt is no longer), if it isn't one they still hold.
//
// What it doesn't do. It never blocks the game: writes and lookups are queued for a background thread, a lookup's answer is
// kept a couple of minutes and used the next time that person is asked about in the same place with the same people near
// (the first ask has nothing extra, as the model's own first answer comes after the written line); the bridge being off or
// slow only means nothing is added. It changes nothing with Language off (the model's prompts are the only reader). Nothing leaves
// the PC: only a loopback address is used. Only the memories' plain words go (no ids but the person's own, as the archive's
// key for them; the log never prints a memory).
//
// Plain C# (net48, C# 7.3), no game. The transport is a seam (IFluctTransport) so the tests run without a network; the tests
// in tests/fluctlight also run it against the real bridge and a real FluctlightDB brain.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace EnrageWestworld.Core
{
    // ---- what goes over the wire (the bridge's JSON; fluctlight/fluctlight_bridge.py) ------------------------------

    [DataContract]
    public sealed class FluctItem
    {
        [DataMember(Name = "person")] public string Person;
        [DataMember(Name = "text")] public string Text;
        [DataMember(Name = "kind")] public string Kind;
        [DataMember(Name = "at")] public long At;           // the game minute it happened
        [DataMember(Name = "strength")] public int Strength;   // 0 .. 100
        [DataMember(Name = "h")] public long H;             // FluctlightMemory.HashOf: the memory's own identity (stable between runs)
    }

    [DataContract] public sealed class FluctRemember { [DataMember(Name = "items")] public List<FluctItem> Items; }
    [DataContract] public sealed class FluctRecallAsk { [DataMember(Name = "person")] public string Person; [DataMember(Name = "cue")] public string Cue; [DataMember(Name = "limit")] public int Limit; }
    [DataContract] public sealed class FluctRecallReply { [DataMember(Name = "memories")] public List<FluctFound> Memories; }
    [DataContract] public sealed class FluctRememberReply { [DataMember(Name = "stored")] public int Stored; [DataMember(Name = "duplicates")] public int Duplicates; }

    /// A memory the archive gave back.
    [DataContract]
    public sealed class FluctFound
    {
        [DataMember(Name = "text")] public string Text;
        [DataMember(Name = "kind")] public string Kind;
        [DataMember(Name = "at")] public long At;
        [DataMember(Name = "h")] public long H;
        [DataMember(Name = "score")] public double Score;
    }

    /// How the link reaches the bridge: one POST, the reply's body; throws when it can't be reached or it says no.
    public interface IFluctTransport
    {
        string Post(string path, string json, int timeoutMs);
    }

    /// The real transport: HTTP to the bridge, loopback only.
    public sealed class HttpFluctTransport : IFluctTransport
    {
        private readonly string _url;

        public HttpFluctTransport(string baseUrl)
        {
            _url = (baseUrl ?? "").TrimEnd('/');
        }

        public string Post(string path, string json, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(_url + path);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Proxy = null;   // a loopback call never goes through a proxy (and looking one up costs a second the first time)
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            byte[] body = Encoding.UTF8.GetBytes(json);
            req.ContentLength = body.Length;
            using (Stream s = req.GetRequestStream())
                s.Write(body, 0, body.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rd = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return rd.ReadToEnd();
        }
    }

    // ---- the words, the cue and the merge: pure, tested -------------------------------------------------------------

    public static class FluctlightMemory
    {
        public const double MinScore = 0.7;   // the bridge's activation for a cue that shares a word or more with the memory (0.8 for one word, near 1.9 for two, in a brain checked 2026-12-11); below that it isn't "the memory this moment calls up"

        /// FNV-1a, 32 bits, as a positive number: the same text gives the same number on every run and every machine
        /// (string.GetHashCode doesn't promise that).
        public static long Fnv(string s)
        {
            uint h = 2166136261;
            if (s != null)
                foreach (char c in s)
                {
                    h ^= (uint)c;
                    h *= 16777619;
                }
            return h;
        }

        /// A memory's identity for this person: the same thing noted again is the same memory (Minds.Note's Key), else what
        /// makes it that event.
        public static long HashOf(string personId, MindMemory m)
        {
            if (m == null)
                return 0;
            string id = m.Key != null ? "k:" + m.Key : "e:" + m.Kind + "|" + m.Sub + "|" + m.At + "|" + (m.Names != null ? string.Join(",", m.Names) : "");
            return Fnv(personId + "|" + id);
        }

        /// A memory in plain words, with nothing the person wouldn't know: no ids, no numbers but what they'd say.
        public static string TextOf(MindMemory m)
        {
            if (m == null)
                return null;
            string what = (m.Sub ?? m.Kind ?? "").Replace(':', ' ').Trim();
            if (what.Length == 0)
                return null;
            var names = new List<string>();
            if (m.Names != null)
                foreach (string n in m.Names)
                    if (!string.IsNullOrWhiteSpace(n))
                        names.Add(n.Trim());
            var b = new StringBuilder(96);
            b.Append(what).Append(" involving ").Append(names.Count > 0 ? string.Join(" and ", names) : "somebody");
            if (!string.IsNullOrEmpty(m.Town))
                b.Append(" in ").Append(m.Town);
            if (!string.IsNullOrEmpty(m.Place))
                b.Append(", at the ").Append(m.Place);
            b.Append("; ").Append(m.From != null ? "they heard of it from someone" : m.How == "did" ? "they did it" : m.How == "saw" ? "they saw it" : "they heard of it");
            if (m.Feel >= 2) b.Append("; it pleased them greatly");
            else if (m.Feel == 1) b.Append("; it pleased them");
            else if (m.Feel == -1) b.Append("; it troubled them");
            else if (m.Feel <= -2) b.Append("; it angered or frightened them");
            return b.ToString();
        }

        /// What to ask the archive for this moment: whom it's about and who's in sight (by name), where they are. Null when
        /// there is nothing to go on (the lookup only means something with a name or a place in it).
        public static string Cue(LanguageRequest r)
        {
            if (r == null)
                return null;
            var words = new List<string>();
            Action<string> add = s =>
            {
                if (!string.IsNullOrWhiteSpace(s) && !words.Contains(s.Trim()))
                    words.Add(s.Trim());
            };
            if (r.About != null && r.About != "you" && r.About != "a stranger")
                add(r.About);
            foreach (string n in r.Near)
                add(n);
            if (words.Count == 0 && string.IsNullOrEmpty(r.Place))
                return null;   // a town alone matches every memory of it
            add(r.Place);
            add(r.Town);
            return string.Join(" ", words);
        }

        /// A found memory as the prompt's line: its words, and how long ago if it's known.
        public static string LineOf(FluctFound f, long now)
        {
            if (f == null || string.IsNullOrWhiteSpace(f.Text))
                return null;
            string t = f.Text.Trim().TrimEnd('.');
            if (f.At <= 0 || now <= 0 || f.At > now)
                return t;
            long ago = now - f.At;
            return t + ", " + (ago < 90 ? "just now" : ago < 1440 ? (ago / 60) + " hours ago" : ago < 2880 ? "yesterday" : (ago / 1440) + " days ago");
        }

        /// Puts the best found memory the person doesn't still hold into the request's memories (the prompt shows two): after
        /// the first, in the second's place. Nothing found, or only what they hold: the request is as it was. True if one went in.
        public static bool Merge(LanguageRequest r, List<FluctFound> found, ICollection<long> held, long now)
        {
            if (r == null || found == null)
                return false;
            FluctFound best = null;
            foreach (FluctFound f in found)
            {
                if (f == null || f.Score < MinScore || string.IsNullOrWhiteSpace(f.Text) || held != null && held.Contains(f.H))
                    continue;
                if (best == null || f.Score > best.Score)
                    best = f;
            }
            string line = LineOf(best, now);
            if (line == null || r.Memories.Contains(line))
                return false;
            while (r.Memories.Count >= Language.MemoriesInRequest)
                r.Memories.RemoveAt(r.Memories.Count - 1);
            r.Memories.Add(line);
            return true;
        }

        /// Whether this is an address on this PC (the archive is never anywhere else).
        public static bool IsLocal(string url)
        {
            Uri u;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != Uri.UriSchemeHttp)
                return false;
            string h = u.Host;
            return h == "127.0.0.1" || h == "localhost" || h == "::1" || h == "[::1]";
        }

        // ---- JSON by DataContract (as Store does) ----

        internal static string Json<T>(T value)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(ms, value);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        internal static T Read<T>(string json) where T : class
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json ?? "")))
                return new DataContractJsonSerializer(typeof(T)).ReadObject(ms) as T;
        }
    }

    // ---- the link: queues, a cache, one background thread -----------------------------------------------------------

    /// One of these per Engine while [Mind] FluctlightMemory is on. Thread-safe: the game thread calls Pulse and Enrich, the
    /// worker does the talking. Nothing here ever throws to the game.
    public sealed class FluctlightLink
    {
        public const int SweepMs = 3000, PerSweep = 300, BatchOf = 50, MaxWrites = 4000, MaxAsks = 12, MaxCached = 400;
        public const int FreshMs = 120000, TimeoutMs = 1500, DownMs = 60000, GiveUpAfter = 3, IdleExitMs = 30000, LookupsOf = 3;

        private readonly object _lock = new object();
        private readonly IFluctTransport _net;
        private readonly Action<string> _log;
        private readonly Func<int> _clock;
        private readonly string _url;
        private readonly bool _threaded;

        private readonly Queue<FluctItem> _writes = new Queue<FluctItem>();
        private readonly HashSet<long> _sent = new HashSet<long>();
        private readonly Queue<KeyValuePair<string, FluctRecallAsk>> _asks = new Queue<KeyValuePair<string, FluctRecallAsk>>();
        private readonly HashSet<string> _asking = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, Cached> _cache = new Dictionary<string, Cached>(StringComparer.Ordinal);
        private Thread _thread;
        private int _lastSweepMs, _failures, _downUntilMs, _idleSince;
        private bool _swept, _down, _everAnswered, _sleepDue;
        private long _lastDay = -1;
        public int Queued, Stored, Duplicates, Lookups, Found, Used, Failed, Dropped;

        private sealed class Cached { public List<FluctFound> Items; public int AtMs; }

        /// 'transport' and 'clock' are for the tests; 'threaded' false leaves the work to Work().
        public FluctlightLink(string url, Action<string> log, IFluctTransport transport = null, Func<int> clock = null, bool threaded = true)
        {
            _url = url;
            _log = log;
            _net = transport ?? new HttpFluctTransport(url);
            _clock = clock ?? (() => Environment.TickCount);
            _threaded = threaded;
        }

        public string Url { get { return _url; } }

        // ---- the game thread ----

        /// Every few seconds: people's memories not yet in the archive are queued for it (a few hundred at a time, so a big
        /// save starts without a hitch), and at each new game day the archive is asked to sleep (FluctlightDB's consolidation).
        public void Pulse(Store store, int nowMs)
        {
            if (store == null || store.People == null)
                return;
            if (_swept && nowMs - _lastSweepMs < SweepMs)
                return;
            _swept = true;
            _lastSweepMs = nowMs;
            long now = store.LastGameMin;
            int added = 0;
            lock (_lock)
            {
                if (_sent.Count > 200000)
                    _sent.Clear();   // the bridge knows what it has (it answers "duplicate"): a clean slate costs a resend, no more
                foreach (PersonState st in store.People.Values)
                {
                    if (st == null || st.Id == null || st.Mind == null)
                        continue;
                    foreach (MindMemory m in st.Mind)
                    {
                        if (m == null || m.DueAt > now)
                            continue;   // word that hasn't reached them yet isn't theirs
                        long h = FluctlightMemory.HashOf(st.Id, m);
                        string text = FluctlightMemory.TextOf(m);
                        if (text == null || _sent.Contains(h))
                            continue;
                        if (added >= PerSweep)
                            goto Done;
                        _sent.Add(h);
                        Enqueue(new FluctItem { Person = st.Id, Text = text, Kind = m.Kind ?? "", At = m.At, Strength = m.Strength, H = h });
                        added++;
                    }
                }
                Done:
                long day = now / 1440;
                if (_lastDay >= 0 && day > _lastDay && Stored + Duplicates > 0)
                    _sleepDue = true;
                _lastDay = day;
                if (added > 0 || _sleepDue)
                    Wake();
            }
        }

        /// Adds, to a thought's request, the memory from the archive that fits this moment, if the answer to an earlier look
        /// is in; and asks again if it's old or never asked. Returns true when a memory was added.
        public bool Enrich(LanguageRequest r, string personId, PersonState st, int nowMs, long gameNow)
        {
            if (r == null || personId == null)
                return false;
            string cue = FluctlightMemory.Cue(r);
            if (cue == null)
                return false;
            string key = personId + "|" + cue;
            Cached c;
            lock (_lock)
            {
                bool have = _cache.TryGetValue(key, out c);
                bool up = !_down || nowMs - _downUntilMs >= 0;
                if (up && (!have || nowMs - c.AtMs > FreshMs) && !_asking.Contains(key) && _asks.Count < MaxAsks)
                {
                    _asking.Add(key);
                    _asks.Enqueue(new KeyValuePair<string, FluctRecallAsk>(key, new FluctRecallAsk { Person = personId, Cue = cue, Limit = LookupsOf }));
                    Wake();
                }
            }
            if (c == null)
                return false;
            HashSet<long> held = null;
            if (st != null && st.Mind != null)
            {
                held = new HashSet<long>();
                foreach (MindMemory m in st.Mind)
                    if (m != null)
                        held.Add(FluctlightMemory.HashOf(personId, m));
            }
            bool did = FluctlightMemory.Merge(r, c.Items, held, gameNow);
            if (did)
                lock (_lock)
                    Used++;
            return did;
        }

        public string Status()
        {
            lock (_lock)
                return "FLUCT " + _url + ": " + (_down ? "not answering" : _everAnswered ? "up" : "not heard from yet") + "; " + Stored + " stored, " + Duplicates + " already there, " + _writes.Count + " waiting; " +
                       Lookups + " lookups, " + Found + " answered with a memory, " + Used + " used in a thought; " + Failed + " failed, " + Dropped + " dropped";
        }

        // ---- the worker ----

        private void Enqueue(FluctItem it)   // under the lock
        {
            if (_writes.Count >= MaxWrites)
            {
                _writes.Dequeue();   // the oldest waits no longer: it is re-sent at the next session's sweep, since it was never delivered
                Dropped++;
            }
            _writes.Enqueue(it);
            Queued++;
        }

        private void Wake()   // under the lock
        {
            if (_threaded && _thread == null)
            {
                _thread = new Thread(Loop) { IsBackground = true, Name = "RealNPCs FluctlightDB", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
            Monitor.PulseAll(_lock);
        }

        private bool HasWork()   // under the lock
        {
            return _asks.Count > 0 || _writes.Count > 0 || _sleepDue;
        }

        private void Loop()
        {
            int idleFrom = _clock();
            while (true)
            {
                bool did;
                try { did = Work(); } catch (Exception ex) { did = false; Fail("worker: " + ex.GetType().Name); }
                lock (_lock)
                {
                    if (did)
                    {
                        idleFrom = _clock();
                        continue;
                    }
                    if (HasWork() && !(_down && _clock() - _downUntilMs < 0))
                        continue;
                    if (_clock() - idleFrom > IdleExitMs && !HasWork())
                    {
                        _thread = null;   // asked for again, it starts again
                        return;
                    }
                    Monitor.Wait(_lock, 1000);
                }
            }
        }

        /// One piece of work, in order: a lookup (someone is waiting on it), a batch of writes, a sleep. False when there's nothing
        /// to do (or the bridge is being left alone for a minute).
        public bool Work()
        {
            KeyValuePair<string, FluctRecallAsk> ask = default(KeyValuePair<string, FluctRecallAsk>);
            List<FluctItem> batch = null;
            bool sleep = false;
            lock (_lock)
            {
                if (_down && _clock() - _downUntilMs < 0)
                    return false;
                if (_asks.Count > 0)
                    ask = _asks.Dequeue();
                else if (_writes.Count > 0)
                {
                    batch = new List<FluctItem>();
                    while (_writes.Count > 0 && batch.Count < BatchOf)
                        batch.Add(_writes.Dequeue());
                }
                else if (_sleepDue)
                {
                    _sleepDue = false;
                    sleep = true;
                }
                else
                    return false;
            }
            try
            {
                if (ask.Value != null)
                {
                    FluctRecallReply rep = FluctlightMemory.Read<FluctRecallReply>(_net.Post("/recall", FluctlightMemory.Json(ask.Value), TimeoutMs));
                    lock (_lock)
                    {
                        _asking.Remove(ask.Key);
                        if (_cache.Count >= MaxCached)
                            _cache.Clear();
                        var items = rep != null && rep.Memories != null ? rep.Memories : new List<FluctFound>();
                        _cache[ask.Key] = new Cached { Items = items, AtMs = _clock() };
                        Lookups++;
                        if (items.Count > 0)
                            Found++;
                    }
                }
                else if (batch != null)
                {
                    FluctRememberReply rep = FluctlightMemory.Read<FluctRememberReply>(_net.Post("/remember", FluctlightMemory.Json(new FluctRemember { Items = batch }), TimeoutMs));
                    lock (_lock)
                    {
                        Stored += rep != null ? rep.Stored : 0;
                        Duplicates += rep != null ? rep.Duplicates : 0;
                    }
                }
                else if (sleep)
                    _net.Post("/sleep", "{}", 30000);   // consolidation can take longer than a lookup
                Answered();
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (ask.Value != null)
                        _asking.Remove(ask.Key);
                    if (batch != null)
                    {
                        var rest = new List<FluctItem>(_writes);
                        _writes.Clear();
                        foreach (FluctItem it in batch)   // not delivered: first in line again
                            _writes.Enqueue(it);
                        foreach (FluctItem it in rest)
                            _writes.Enqueue(it);
                        while (_writes.Count > MaxWrites)
                        {
                            _writes.Dequeue();
                            Dropped++;
                        }
                    }
                    if (sleep)
                        _sleepDue = true;
                }
                Fail(ex is WebException ? "no answer" : ex.GetType().Name);
            }
            return true;
        }

        private void Answered()
        {
            bool first, back;
            lock (_lock)
            {
                first = !_everAnswered;
                back = _down;
                _everAnswered = true;
                _failures = 0;
                _down = false;
            }
            if (first && !back)
                _log?.Invoke("FluctlightDB memory: the bridge answered at " + _url + ".");
            else if (back)
                _log?.Invoke("FluctlightDB memory: the bridge is answering again.");
        }

        private void Fail(string why)
        {
            bool tell = false;
            lock (_lock)
            {
                Failed++;
                _failures++;
                if (_failures >= GiveUpAfter && !_down)
                {
                    _down = true;
                    tell = true;
                }
                if (_down)
                    _downUntilMs = _clock() + DownMs;
            }
            if (tell)
                _log?.Invoke("FluctlightDB memory: nothing answers at " + _url + " (" + why + "); thoughts go on without it, and it's tried again in a minute. Is fluctlight/start-fluctlight-bridge.cmd running?");
        }
    }
}
