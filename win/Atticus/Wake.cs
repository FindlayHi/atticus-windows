// "Hey Atticus" (Settings → wake, off by default; settings.json wakeWord, "a|b" for other spellings): a wake word read by
// the same Whisper model as the shortcut, so nothing new to download. The mic stays open; a plain loudness gate cuts it
// into utterances (sound, then 0.7 s of quiet), and each short one (under 8 s) is read on this PC. Greeting + name at the
// very start runs the rest ("Hey Atticus, open Chrome"); the name alone arms a few seconds in which the next utterance is
// the request, so nothing said right after the name is lost. wake.log keeps a heartbeat and whether each utterance woke
// it, never the words; wakeLevel is the loudness knob.
// One Whisper pass per short utterance costs CPU in a talkative room; a keyword model (openWakeWord) would be lighter.
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace Atticus;

static class Wake
{
    public const int Rate = 16000;
    const double Window = 6;   // seconds after the name alone
    static WaveIn mic;
    static readonly Gate gate = new();
    static int reading;        // one Whisper pass at a time
    static DateTime beat, looked;
    static int device;
    public static DateTime ArmedUntil;

    public static void Apply()   // on at launch; off while paused or switched off in Settings (the mic is free again)
    {
        bool want = Prefs.Bool("wake") && !Prefs.Bool("paused");
        if (want == (mic != null)) return;
        ArmedUntil = default;
        if (!want) { var m = mic; mic = null; try { m.StopRecording(); } catch { } m.Dispose(); return; }
        try
        {
            device = Speech.MicNumber();
            var m = new WaveIn { DeviceNumber = device, WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 50 };
            m.DataAvailable += (_, e) => Feed(Floats(e.Buffer, e.BytesRecorded));
            m.RecordingStopped += (_, _) => { if (mic == m) Program.Post(Restart); };   // the earbuds went away mid-recording
            mic = m;
            m.StartRecording();
            Log($"started, word: {Prefs.Str("wakeWord")}, mic: {WaveIn.GetCapabilities(device).ProductName}");
        }
        catch (Exception x) { mic?.Dispose(); mic = null; Program.Err("wake: " + x.Message); }   // no mic: the shortcut still works
    }

    static void Restart()   // the talking mic changed (earbuds in or out): follow it
    {
        if (mic == null) return;
        var m = mic; mic = null;
        try { m.StopRecording(); } catch { }
        m.Dispose();
        Apply();
    }

    public static float[] Floats(byte[] b, int n)
    {
        var f = new float[n / 2];
        for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, i * 2) / 32768f;
        return f;
    }

    static void Feed(float[] f)
    {
        var b = Program.Box;
        if (b == null || b.busy || b.Listening || Voice.Speaking || !Program.Speech.Ready) { gate.Reset(); return; }   // never while Atticus works
        if ((DateTime.Now - beat).TotalMinutes >= 5) { beat = DateTime.Now; Log($"alive, noise floor {gate.Floor:0.0000}, {gate.Sent} heard, {gate.Dropped} too long"); }
        if ((DateTime.Now - looked).TotalSeconds >= 10) { looked = DateTime.Now; Task.Run(() => { if (Speech.MicNumber() != device) Program.Post(Restart); }); }
        if (gate.Feed(f) is { } u) _ = Hear(u);
    }

    static async Task Hear(float[] u)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1) { Log("skipped: still reading the last one"); return; }
        try
        {
            var t0 = DateTime.Now;
            var text = await Program.Speech.TranscribeOnce(u, Prompt);
            var (fired, rest) = Decide(text, DateTime.Now < ArmedUntil);
            Log($"{(fired ? "WAKE" : "no")}\t{u.Length / (double)Rate:0.0}s, read in {(DateTime.Now - t0).TotalSeconds:0.0}s");   // never the words
            if (fired) Program.Post(() => Program.Box.Woke(rest));
        }
        catch (Exception x) { Log("error: " + x.Message); }
        finally { reading = 0; }
    }

    // The shortcut's usual hints, then the phrase (it weighs most last): without the phrase a short, quiet name through
    // earbuds came out as another word; without the hints "open Chrome" came out "open crow".
    static string Prompt => Overlay.Hints() + " Hey " + System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Prefs.Str("wakeWord").Split('|')[0].Trim()) + ".";

    // armed: the name just came alone, so any words are the request.
    public static (bool fired, string rest) Decide(string text, bool armed)
    {
        var m = Match(text, Prefs.Str("wakeWord"));
        return m.fired ? m : armed && text != "" ? (true, text) : (false, "");
    }

    // The name at the very start, after a greeting ("Hey Atticus, open Chrome." -> "open Chrome."), or the name alone.
    public static (bool fired, string rest) Match(string text, string word)
    {
        var name = "(?:" + string.Join("|", word.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(w => Regex.Escape(w.Trim()))) + ")";
        var m = Regex.Match(text, $@"^\W*((?:hey|hi|hay|high|okay|ok)\W+)?{name}\b\W*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return (false, "");
        var rest = m.Groups[2].Value.Trim();
        return m.Groups[1].Success || rest == "" ? (true, rest) : (false, "");   // "Atticus said…" is talk, not a wake
    }

    static void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(Paths.Config, "wake.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{line}\n"); } catch { }
    }

    // --wake <wav | seconds of live mic>: the same gate, Whisper and matcher, printed instead of acted on.
    public static int Diagnose(string src, string save = null)
    {
        var frames = new List<float[]>();
        if (double.TryParse(src, out var secs))   // every mic at once: which one hears the user? The loudest goes through the gate.
        {
            static float Rms(float[] f) => MathF.Sqrt(f.Sum(s => s * s) / Math.Max(1, f.Length));
            var all = Enumerable.Range(0, WaveIn.DeviceCount).Select(i => (name: WaveIn.GetCapabilities(i).ProductName, frames: new List<float[]>(),
                mic: new WaveIn { DeviceNumber = i, WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 50 })).ToList();
            foreach (var d in all) { var fs = d.frames; d.mic.DataAvailable += (_, e) => { lock (fs) fs.Add(Floats(e.Buffer, e.BytesRecorded)); }; d.mic.StartRecording(); }
            Thread.Sleep(TimeSpan.FromSeconds(secs));
            foreach (var d in all) { d.mic.StopRecording(); d.mic.Dispose(); }
            foreach (var (name, fs, _) in all)
                Console.WriteLine($"{name}: loudest per second " + string.Join(" ", fs.Chunk(20).Select(c => c.Max(Rms).ToString("0.000"))));
            frames = all.OrderByDescending(d => d.frames.Count == 0 ? 0 : d.frames.Max(Rms)).First().frames;
            if (save != null) { using var w = new WaveFileWriter(save, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)); foreach (var f in frames) w.WriteSamples(f, 0, f.Length); }   // to retry offline
        }
        else
        {
            using var r = new AudioFileReader(src);
            ISampleProvider s = r.WaveFormat.SampleRate == Rate ? r : new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(r, Rate);
            var buf = new float[800]; int n;
            while ((n = s.Read(buf.AsSpan())) > 0) frames.Add(buf.Take(n).ToArray());
            for (int i = 0; i < 20; i++) frames.Add(new float[800]);   // a second of quiet after the file
        }
        var g = new Gate(); int hits = 0; double at = 0, armedUntil = -1;
        foreach (var f in frames)
        {
            at += f.Length / (double)Rate;
            if (g.Feed(f) is not { } u) continue;
            var text = Program.Speech.TranscribeOnce(u, Prompt).Result;
            var (fired, rest) = Decide(text, at < armedUntil);
            if (fired) { hits++; armedUntil = rest == "" ? at + Window : -1; }
            Console.WriteLine($"{at,5:0.0}s  {u.Length / (double)Rate:0.0}s  {(fired ? "WAKE" : "no  ")}  \"{text}\"{(fired ? rest == "" ? "  → listening for the request" : $"  → request: {rest}" : "")}");
        }
        Console.WriteLine($"noise floor {g.Floor:0.0000}, {g.Sent} utterances, {g.Dropped} too long");
        return hits;
    }

    // Sound, then quiet: a fixed ratio over a slow noise floor; a real VAD (Silero) if it splits words or never closes.
    sealed class Gate
    {
        readonly List<float> cur = new();
        readonly Queue<float[]> pre = new();
        bool talking;
        int quiet, loudSamples;
        public float Floor = 0.003f;
        public int Sent, Dropped;

        public void Reset() { talking = false; cur.Clear(); pre.Clear(); }

        public float[] Feed(float[] f)
        {
            float sum = 0; foreach (var s in f) sum += s * s;
            var rms = MathF.Sqrt(sum / Math.Max(1, f.Length));
            bool loud = rms > Math.Max(Floor * 3, (float)Prefs.Num("wakeLevel"));
            if (!talking)
            {
                if (!loud) Floor += (rms - Floor) * 0.05f;
                pre.Enqueue(f); if (pre.Count > 6) pre.Dequeue();   // keep ~300 ms before the first loud bit
                if (!loud) return null;
                talking = true; quiet = 0; loudSamples = 0; cur.Clear();
                foreach (var p in pre) cur.AddRange(p);
                pre.Clear();
                return null;
            }
            cur.AddRange(f);
            if (loud) { quiet = 0; loudSamples += f.Length; } else quiet += f.Length;
            if (cur.Count > Rate * 8)   // a conversation, not a wake: skip it, and let a steady loud room raise the floor
            {
                Floor = Math.Max(Floor, rms / 2); Dropped++; Reset();
                return null;
            }
            if (quiet < Rate * 7 / 10) return null;
            talking = false;
            var u = cur.ToArray(); cur.Clear();
            if (loudSamples < Rate * 3 / 10) return null;   // a click or a bump, not a word
            Sent++;
            return u;
        }
    }
}
