// ScreenVoiceRecorder —— 边玩游戏边用嘴说问题，自动记录「画面 + 语音分段 + 时间戳」
// 用途：把游戏里遇到的问题（画面 + 口述）打包成可复核的记录，交给 AI 或同事生成问题清单与改造方案。
// 编译：pwsh -File build.ps1
//       （等价：csc /target:winexe /optimize /out:ScreenVoiceRecorder.exe Recorder.cs /r:System.Windows.Forms.dll /r:System.Drawing.dll）
// 无第三方依赖：.NET Framework 4 + winmm(waveIn) + GDI/User32。
// 许可：MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SVR
{
    static class W
    {
        public const int WAVE_MAPPER = -1;
        public const int CALLBACK_FUNCTION = 0x30000;
        public const int WIM_DATA = 0x3C0;

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEFORMATEX
        {
            public short wFormatTag;
            public short nChannels;
            public int nSamplesPerSec;
            public int nAvgBytesPerSec;
            public short nBlockAlign;
            public short wBitsPerSample;
            public short cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public IntPtr lpData;
            public int dwBufferLength;
            public int dwBytesRecorded;
            public IntPtr dwUser;
            public int dwFlags;
            public int dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        public delegate void WaveInProc(IntPtr hwi, int uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

        [DllImport("winmm.dll")]
        public static extern int waveInGetNumDevs();
        [DllImport("winmm.dll")]
        public static extern int waveInOpen(out IntPtr hwi, int uDeviceID, ref WAVEFORMATEX lpFormat, WaveInProc dwCallback, IntPtr dwInstance, int dwFlags);
        [DllImport("winmm.dll")]
        public static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pHdr, int cbHdr);
        [DllImport("winmm.dll")]
        public static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pHdr, int cbHdr);
        [DllImport("winmm.dll")]
        public static extern int waveInAddBuffer(IntPtr hwi, IntPtr pHdr, int cbHdr);
        [DllImport("winmm.dll")]
        public static extern int waveInStart(IntPtr hwi);
        [DllImport("winmm.dll")]
        public static extern int waveInStop(IntPtr hwi);
        [DllImport("winmm.dll")]
        public static extern int waveInReset(IntPtr hwi);
        [DllImport("winmm.dll")]
        public static extern int waveInClose(IntPtr hwi);

        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);
        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }

    class Engine
    {
        // 音频参数
        const int SR = 16000;
        const int BLOCK_BYTES = 3200;     // 16kHz*16bit*单声道 = 32000 B/s，3200B = 100ms
        const int BUF_COUNT = 12;

        public bool Running;
        public string OutDir;
        public string FramesDir;
        public string VoiceDir;
        public long ElapsedMs { get { return _sw == null ? 0 : _sw.ElapsedMilliseconds; } }
        public int FrameCount;
        public int KeyFrameCount;
        public int SegmentCount;
        public int BlackFrames;
        public string AudioError = "";
        public int DeviceCount;
        public int MarkCount;
        bool _markPending;
        public IntPtr TargetHwnd = IntPtr.Zero;
        public string TargetTitle = "整屏";
        public int WindowFailFrames;
        public double Threshold = 400;

        Stopwatch _sw;
        volatile bool _stop;
        IntPtr _hwi = IntPtr.Zero;
        W.WaveInProc _proc;                       // 保持引用防 GC
        readonly List<IntPtr> _hdrs = new List<IntPtr>();
        readonly List<IntPtr> _bufs = new List<IntPtr>();
        readonly object _qLock = new object();
        readonly Queue<IntPtr> _done = new Queue<IntPtr>();
        ManualResetEvent _evt = new ManualResetEvent(false);
        readonly List<string> _timeline = new List<string>();
        readonly List<string> _segRows = new List<string>();
        long _lastVoiceMs = -10000;
        int _sw2, _sh2;

        // VAD 状态
        bool _inSeg;
        long _segStartMs;
        int _silenceBlocks;
        int _voiceStreak;
        double _noiseFloor = 500;
        MemoryStream _seg;
        readonly Queue<byte[]> _pre = new Queue<byte[]>();
        int _preMs;

        public void Start(string dir)
        {
            _sw = Stopwatch.StartNew();
            _stop = false;
            OutDir = dir;
            FramesDir = Path.Combine(dir, "frames");
            VoiceDir = Path.Combine(dir, "voice");
            Directory.CreateDirectory(FramesDir);
            Directory.CreateDirectory(VoiceDir);

            Rectangle b = Screen.PrimaryScreen.Bounds;
            _sw2 = b.Width; _sh2 = b.Height;
            if (TargetHwnd != IntPtr.Zero)
            {
                RECT rc;
                if (Win.IsWindow(TargetHwnd) && Win.GetClientRect(TargetHwnd, out rc))
                {
                    _sw2 = rc.Right - rc.Left; _sh2 = rc.Bottom - rc.Top;
                }
                else
                {
                    TargetHwnd = IntPtr.Zero;
                    TargetTitle = "整屏（目标窗口已失效，自动回退）";
                }
            }

            OpenMic();
            Thread t1 = new Thread(new ThreadStart(CaptureLoop));
            t1.IsBackground = true; t1.Start();
            if (_hwi != IntPtr.Zero)
            {
                Thread t2 = new Thread(new ThreadStart(AudioLoop));
                t2.IsBackground = true; t2.Start();
            }
            Running = true;
        }

        void OpenMic()
        {
            DeviceCount = W.waveInGetNumDevs();
            if (DeviceCount == 0)
            {
                AudioError = "未检测到录音设备：系统里没有启用的麦克风。插上耳麦后在 设置→系统→声音→输入 里确认，再开始录制。";
                return;
            }
            W.WAVEFORMATEX fmt = new W.WAVEFORMATEX();
            fmt.wFormatTag = 1; fmt.nChannels = 1; fmt.nSamplesPerSec = SR;
            fmt.wBitsPerSample = 16; fmt.nBlockAlign = 2; fmt.nAvgBytesPerSec = SR * 2; fmt.cbSize = 0;
            _proc = new W.WaveInProc(OnWave);
            int rc = W.waveInOpen(out _hwi, W.WAVE_MAPPER, ref fmt, _proc, IntPtr.Zero, W.CALLBACK_FUNCTION);
            if (rc != 0)
            {
                AudioError = "麦克风打开失败(rc=" + rc + ")，本次只记录画面。请检查系统是否有录音设备且未被静音。";
                _hwi = IntPtr.Zero;
                return;
            }
            for (int i = 0; i < BUF_COUNT; i++)
            {
                IntPtr data = Marshal.AllocHGlobal(BLOCK_BYTES);
                IntPtr hdr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(W.WAVEHDR)));
                W.WAVEHDR h = new W.WAVEHDR();
                h.lpData = data; h.dwBufferLength = BLOCK_BYTES;
                Marshal.StructureToPtr(h, hdr, false);
                W.waveInPrepareHeader(_hwi, hdr, Marshal.SizeOf(typeof(W.WAVEHDR)));
                W.waveInAddBuffer(_hwi, hdr, Marshal.SizeOf(typeof(W.WAVEHDR)));
                _hdrs.Add(hdr); _bufs.Add(data);
            }
            W.waveInStart(_hwi);
        }

        void OnWave(IntPtr hwi, int msg, IntPtr inst, IntPtr p1, IntPtr p2)
        {
            if (msg == W.WIM_DATA)
            {
                lock (_qLock) _done.Enqueue(p1);
                _evt.Set();
            }
        }

        void AudioLoop()
        {
            while (!_stop)
            {
                _evt.WaitOne(80);
                _evt.Reset();
                while (true)
                {
                    IntPtr hdr;
                    lock (_qLock)
                    {
                        if (_done.Count == 0) break;
                        hdr = _done.Dequeue();
                    }
                    W.WAVEHDR h = (W.WAVEHDR)Marshal.PtrToStructure(hdr, typeof(W.WAVEHDR));
                    int n = h.dwBytesRecorded;
                    if (n <= 0) n = h.dwBufferLength;
                    byte[] data = new byte[n];
                    if (n > 0) Marshal.Copy(h.lpData, data, 0, n);
                    W.waveInUnprepareHeader(_hwi, hdr, Marshal.SizeOf(typeof(W.WAVEHDR)));
                    W.waveInPrepareHeader(_hwi, hdr, Marshal.SizeOf(typeof(W.WAVEHDR)));
                    W.waveInAddBuffer(_hwi, hdr, Marshal.SizeOf(typeof(W.WAVEHDR)));
                    if (!_stop) ProcessBlock(data);
                }
            }
        }

        double Rms(byte[] b)
        {
            double sum = 0; int c = 0;
            for (int i = 0; i + 1 < b.Length; i += 2)
            {
                short s = (short)(b[i] | (b[i + 1] << 8));
                sum += (double)s * s; c++;
            }
            return c == 0 ? 0 : Math.Sqrt(sum / c);
        }

        void ProcessBlock(byte[] data)
        {
            long now = _sw.ElapsedMilliseconds;
            double rms = Rms(data);
            Threshold = Math.Max(380, _noiseFloor * 2.6);
            bool voice = rms > Threshold;

            if (voice) _lastVoiceMs = now;

            if (!_inSeg)
            {
                if (!voice) _noiseFloor = _noiseFloor * 0.97 + rms * 0.03;
                _pre.Enqueue(data); _preMs += 100;
                while (_preMs > 500 && _pre.Count > 0) { byte[] d = _pre.Dequeue(); _preMs -= 100; }
                _voiceStreak = voice ? _voiceStreak + 1 : 0;
                if (_voiceStreak >= 2)
                {
                    _inSeg = true;
                    _seg = new MemoryStream();
                    foreach (byte[] d in _pre) _seg.Write(d, 0, d.Length);
                    _segStartMs = Math.Max(0, now - 200);
                    _silenceBlocks = 0;
                    _voiceStreak = 0;
                }
            }
            else
            {
                _seg.Write(data, 0, data.Length);
                if (voice) _silenceBlocks = 0; else _silenceBlocks++;
                long dur = _seg.Length * 1000 / (SR * 2);
                if (_silenceBlocks >= 8 || dur >= 60000) CloseSegment(now);
            }
        }

        void CloseSegment(long now)
        {
            long durMs = _seg.Length * 1000 / (SR * 2);
            int trim = _silenceBlocks * 100;
            if (trim > 0 && durMs - trim > 300) durMs -= trim;      // 掐掉尾部静音
            if (durMs < 400) { _inSeg = false; _seg = null; _silenceBlocks = 0; return; }

            SegmentCount++;
            int idx = SegmentCount;
            string t = Fmt((int)(_segStartMs / 1000));
            string name = string.Format("seg-{0:000}-{1}.wav", idx, t.Replace(":", ""));
            string path = Path.Combine(VoiceDir, name);
            byte[] pcm = _seg.ToArray();
            int keepBytes = (int)(durMs * SR * 2 / 1000);
            if (keepBytes < pcm.Length) Array.Resize(ref pcm, keepBytes);
            WriteWav(path, pcm);

            _timeline.Add("{\"t_ms\":" + _segStartMs + ",\"type\":\"voice\",\"dur_ms\":" + durMs + ",\"file\":\"voice/" + name + "\"}");
            _segRows.Add(string.Format("| {0} | {1} | {2:0.0}s | voice/{3} | 待转写 |", idx, t, durMs / 1000.0, name));
            _inSeg = false; _seg = null; _silenceBlocks = 0;
        }

        static void WriteWav(string path, byte[] pcm)
        {
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                int dataLen = pcm.Length;
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + dataLen);
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(SR);
                w.Write(SR * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(dataLen);
                w.Write(pcm);
            }
        }

        void CaptureLoop()
        {
            long lastShot = -3000;
            while (!_stop)
            {
                long now = _sw.ElapsedMilliseconds;
                bool voiceZone = (now - _lastVoiceMs) < 1200;
                long interval = voiceZone ? 500 : 2000;
                if (now - lastShot >= interval)
                {
                    lastShot = now;
                    try { Shot(now, voiceZone); }
                    catch (Exception) { }
                }
                Thread.Sleep(40);
            }
        }

        void Shot(long now, bool key)
        {
            Bitmap src = Grab();
            if (src == null) { WindowFailFrames++; return; }
            using (src)
            {
                int tw = 1280; if (src.Width < tw) tw = src.Width;
                int th = Math.Max(1, (int)((double)src.Height * tw / src.Width));
                using (Bitmap small = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g2 = Graphics.FromImage(small))
                    {
                        g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                        g2.DrawImage(src, new Rectangle(0, 0, tw, th));
                    }
                    double lum = Luma(small);
                    FrameCount++;
                    if (key) KeyFrameCount++;
                    if (lum < 3.0) BlackFrames++;

                    bool mark = _markPending;
                    if (mark) { _markPending = false; MarkCount++; }
                    string suffix = mark ? "_m" : (key ? "_k" : "");
                    string name = string.Format("{0:000000}{1}.jpg", FrameCount, suffix);
                    string path = Path.Combine(FramesDir, name);
                    SaveJpeg(small, path, 72);
                    _timeline.Add("{\"t_ms\":" + now + ",\"type\":\"" + (mark ? "mark" : "frame") + "\",\"file\":\"frames/" + name + "\",\"key\":" + (key ? "true" : "false") + "}");
                }
            }
        }

        Bitmap Grab()
        {
            if (TargetHwnd == IntPtr.Zero)
            {
                Rectangle b = Screen.PrimaryScreen.Bounds;
                _sw2 = b.Width; _sh2 = b.Height;
                Bitmap full = new Bitmap(_sw2, _sh2, PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(full))
                    g.CopyFromScreen(b.X, b.Y, 0, 0, new Size(_sw2, _sh2), CopyPixelOperation.SourceCopy);
                return full;
            }

            if (!Win.IsWindow(TargetHwnd)) return null;
            if (Win.IsIconic(TargetHwnd)) return null;          // 最小化抓不到
            RECT rc;
            if (!Win.GetClientRect(TargetHwnd, out rc)) return null;
            int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
            if (w < 8 || h < 8) return null;
            _sw2 = w; _sh2 = h;

            // 首选：PrintWindow 直接向窗口要画面，被其他窗口遮挡也能抓到
            Bitmap bmp = null;
            bool ok = false;
            try
            {
                bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try { ok = Win.PrintWindow(TargetHwnd, hdc, 3); }   // PW_CLIENTONLY | PW_RENDERFULLCONTENT
                    finally { g.ReleaseHdc(hdc); }
                }
            }
            catch (Exception) { ok = false; }
            if (ok && bmp != null && QuickLuma(bmp) >= 1.0) return bmp;
            if (bmp != null) bmp.Dispose();

            // 兜底：从屏幕抓该窗口客户区（要求窗口在屏幕上可见）
            POINT p = new POINT(); p.X = 0; p.Y = 0;
            if (!Win.ClientToScreen(TargetHwnd, ref p)) return null;
            Rectangle scr = Screen.PrimaryScreen.Bounds;
            int sx = Math.Max(scr.Left, p.X), sy = Math.Max(scr.Top, p.Y);
            int ex = Math.Min(scr.Right, p.X + w), ey = Math.Min(scr.Bottom, p.Y + h);
            if (ex - sx < 8 || ey - sy < 8) return null;
            Bitmap b2 = new Bitmap(ex - sx, ey - sy, PixelFormat.Format24bppRgb);
            using (Graphics g3 = Graphics.FromImage(b2))
                g3.CopyFromScreen(sx, sy, 0, 0, new Size(b2.Width, b2.Height), CopyPixelOperation.SourceCopy);
            return b2;
        }

        static double QuickLuma(Bitmap b)
        {
            int step = Math.Max(8, Math.Max(b.Width, b.Height) / 40);
            double sum = 0; int n = 0;
            for (int y = 0; y < b.Height; y += step)
                for (int x = 0; x < b.Width; x += step)
                {
                    Color c = b.GetPixel(x, y);
                    sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; n++;
                }
            return n == 0 ? 0 : sum / n;
        }

        static double Luma(Bitmap b)
        {
            double sum = 0; int n = 0;
            for (int y = 0; y < b.Height; y += 24)
                for (int x = 0; x < b.Width; x += 24)
                {
                    Color c = b.GetPixel(x, y);
                    sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; n++;
                }
            return n == 0 ? 0 : sum / n;
        }

        static void SaveJpeg(Bitmap bmp, string path, int quality)
        {
            ImageCodecInfo codec = null;
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) { codec = c; break; }
            EncoderParameters ps = new EncoderParameters(1);
            ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            bmp.Save(path, codec, ps);
        }

        public void Mark() { _markPending = true; }

        public void Stop()
        {
            _stop = true;
            Running = false;
            try
            {
                if (_hwi != IntPtr.Zero)
                {
                    W.waveInStop(_hwi);
                    W.waveInReset(_hwi);
                    Thread.Sleep(120);
                    if (_inSeg) CloseSegment(_sw.ElapsedMilliseconds);
                    for (int i = 0; i < _hdrs.Count; i++)
                        W.waveInUnprepareHeader(_hwi, _hdrs[i], Marshal.SizeOf(typeof(W.WAVEHDR)));
                    W.waveInClose(_hwi);
                    _hwi = IntPtr.Zero;
                }
            }
            catch (Exception) { }
            try
            {
                File.WriteAllLines(Path.Combine(OutDir, "timeline.jsonl"), _timeline.ToArray(), Encoding.UTF8);
                WriteSummary();
            }
            catch (Exception) { }
            if (_sw != null) _sw.Stop();
        }

        void WriteSummary()
        {
            StringBuilder sb = new StringBuilder();
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            double sec = ElapsedMs / 1000.0;
            sb.AppendLine("# 录屏语音记录");
            sb.AppendLine();
            sb.AppendLine("- 录制结束：" + stamp);
            sb.AppendLine("- 总时长：" + Fmt((int)(sec)) + "（" + sec.ToString("0.0") + " 秒）");
            sb.AppendLine("- 画面：" + FrameCount + " 帧（其中说话前后关键帧 " + KeyFrameCount + " 张，目录 frames/）");
            sb.AppendLine("- 语音：" + SegmentCount + " 段（目录 voice/，16kHz 单声道）");
            sb.AppendLine("- 手打点：" + MarkCount + " 次（F10，关键帧名带 _m）");
            sb.AppendLine("- 抓取目标：" + TargetTitle + "（" + _sw2 + "×" + _sh2 + "）");
            if (AudioError.Length > 0) sb.AppendLine("- ⚠ " + AudioError);
            if (WindowFailFrames > 0)
                sb.AppendLine("- ⚠ 有 " + WindowFailFrames + " 次没抓到目标窗口（窗口被关掉或最小化），这些时刻没有画面。");
            if (BlackFrames > 5)
                sb.AppendLine("- ⚠ 有 " + BlackFrames + " 帧接近全黑。已选窗口仍黑说明这个游戏不让抓（拒绝 PrintWindow），请改「无边框窗口」模式；整屏模式则多半是「独占全屏」，同样改无边框窗口。");
            sb.AppendLine();
            sb.AppendLine("## 语音时间轴（文字待转写）");
            sb.AppendLine();
            sb.AppendLine("| 段 | 起始 | 时长 | 音频文件 | 转写文字 |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (string r in _segRows) sb.AppendLine(r);
            if (_segRows.Count == 0) sb.AppendLine("| - | - | - | （未检测到语音） | - |");
            sb.AppendLine();
            sb.AppendLine("## 关键帧索引");
            sb.AppendLine();
            sb.AppendLine("关键帧文件名带 `_k` 后缀，对应说话前后 1.2 秒内的画面，逐条时间戳见 `timeline.jsonl`。");
            sb.AppendLine();
            sb.AppendLine("## 下一步");
            sb.AppendLine();
            sb.AppendLine("把这条记录交给助手，说「分析最新记录」，即可得到问题清单与改造方案。");
            File.WriteAllText(Path.Combine(OutDir, "记录.md"), sb.ToString(), new UTF8Encoding(true));

            StringBuilder meta = new StringBuilder();
            meta.AppendLine("{");
            meta.AppendLine("  \"recorded_at\": \"" + stamp + "\",");
            meta.AppendLine("  \"duration_sec\": " + sec.ToString("0.0") + ",");
            meta.AppendLine("  \"screen\": [" + _sw2 + ", " + _sh2 + "],");
            meta.AppendLine("  \"target\": \"" + TargetTitle.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",");
            meta.AppendLine("  \"window_fail_frames\": " + WindowFailFrames + ",");
            meta.AppendLine("  \"frames\": " + FrameCount + ",");
            meta.AppendLine("  \"key_frames\": " + KeyFrameCount + ",");
            meta.AppendLine("  \"segments\": " + SegmentCount + ",");
            meta.AppendLine("  \"black_frames\": " + BlackFrames + ",");
            meta.AppendLine("  \"sample_rate\": 16000,");
            meta.AppendLine("  \"audio_error\": \"" + AudioError.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
            meta.AppendLine("}");
            File.WriteAllText(Path.Combine(OutDir, "meta.json"), meta.ToString(), Encoding.UTF8);
        }

        public static string Fmt(int totalSec)
        {
            int h = totalSec / 3600, m = (totalSec % 3600) / 60, s = totalSec % 60;
            return string.Format("{0:00}:{1:00}:{2:00}", h, m, s);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    class WinTarget
    {
        public IntPtr Handle;
        public string Title;
        public string Proc;
        public override string ToString() { return Title; }
    }

    static class Win
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
        [DllImport("user32.dll")]
        public static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);
        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, int flags);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        public static List<WinTarget> List()
        {
            List<WinTarget> list = new List<WinTarget>();
            int myPid = Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    if (IsIconic(h)) return true;
                    StringBuilder cls = new StringBuilder(256);
                    GetClassNameW(h, cls, 256);
                    string c = cls.ToString();
                    if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Windows.UI.Core.CoreWindow") return true;
                    RECT r;
                    if (!GetClientRect(h, out r)) return true;
                    if (r.Right - r.Left < 240 || r.Bottom - r.Top < 160) return true;
                    StringBuilder sb = new StringBuilder(512);
                    int n = GetWindowTextW(h, sb, 512);
                    if (n <= 0) return true;
                    int pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == myPid) return true;
                    string proc = "";
                    try { proc = Process.GetProcessById(pid).ProcessName; } catch (Exception) { }
                    WinTarget t = new WinTarget();
                    t.Handle = h;
                    t.Title = sb.ToString();
                    t.Proc = proc;
                    list.Add(t);
                }
                catch (Exception) { }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static WinTarget FindByTitle(string kw)
        {
            List<WinTarget> all = List();
            for (int i = 0; i < all.Count; i++)
                if (all[i].Title.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return all[i];
            return null;
        }
    }

    class PickerForm : Form
    {
        ListView lv;
        public WinTarget Selected;

        public PickerForm()
        {
            Text = "选择要记录的窗口";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 420);
            Font = new Font("Microsoft YaHei UI", 9f);

            Label tip = new Label();
            tip.Text = "选中要记录的游戏窗口（录的是这个窗口的画面，不受其他窗口遮挡）：";
            tip.SetBounds(12, 8, 590, 20); Controls.Add(tip);

            lv = new ListView();
            lv.View = View.Details; lv.FullRowSelect = true; lv.MultiSelect = false;
            lv.Columns.Add("窗口标题", 400);
            lv.Columns.Add("进程", 160);
            lv.SetBounds(12, 32, 596, 340);
            lv.DoubleClick += delegate(object s, EventArgs e) { Accept(); };
            Controls.Add(lv);

            Button ok = new Button(); ok.Text = "确定"; ok.SetBounds(420, 382, 88, 30);
            ok.Click += delegate(object s, EventArgs e) { Accept(); }; Controls.Add(ok);
            Button cancel = new Button(); cancel.Text = "取消"; cancel.SetBounds(518, 382, 88, 30);
            cancel.Click += delegate(object s, EventArgs e) { DialogResult = DialogResult.Cancel; Close(); }; Controls.Add(cancel);
            Button refresh = new Button(); refresh.Text = "刷新"; refresh.SetBounds(12, 382, 88, 30);
            refresh.Click += delegate(object s, EventArgs e) { Fill(); }; Controls.Add(refresh);

            Fill();
        }

        void Fill()
        {
            lv.Items.Clear();
            ListViewItem a = new ListViewItem("【整屏】主显示器（默认）");
            a.SubItems.Add("-");
            WinTarget whole = new WinTarget();
            whole.Handle = IntPtr.Zero;
            whole.Title = "整屏（主显示器）";
            whole.Proc = "-";
            a.Tag = whole;
            lv.Items.Add(a);

            foreach (WinTarget t in Win.List())
            {
                ListViewItem it = new ListViewItem(t.Title);
                it.SubItems.Add(t.Proc);
                it.Tag = t;
                lv.Items.Add(it);
            }
            if (lv.Items.Count > 0) lv.Items[0].Selected = true;
        }

        void Accept()
        {
            if (lv.SelectedItems.Count == 0) return;
            Selected = (WinTarget)lv.SelectedItems[0].Tag;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    static class Cfg
    {
        static string IniPath()
        {
            return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "config.ini");
        }

        public static string Root()
        {
            string def = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "录屏记录");
            try
            {
                if (File.Exists(IniPath()))
                {
                    foreach (string line in File.ReadAllLines(IniPath(), Encoding.UTF8))
                    {
                        if (line.StartsWith("output="))
                        {
                            string v = line.Substring(7).Trim().Trim('"');
                            if (v.Length > 0) return v;
                        }
                    }
                }
            }
            catch (Exception) { }
            return def;
        }

        public static void SetRoot(string v)
        {
            try { File.WriteAllText(IniPath(), "output=" + v + Environment.NewLine, Encoding.UTF8); }
            catch (Exception) { }
        }
    }

    class MainForm : Form
    {
        Engine eng = new Engine();
        Label labStatus, labTimer, labHint, labDir, labTarget, labOut;
        Button btnToggle, btnOpen, btnPick, btnOut;
        System.Windows.Forms.Timer ui;
        NotifyIcon tray;
        string baseDir;
        string dirRoot;

        public MainForm()
        {
            dirRoot = Cfg.Root();
            baseDir = Path.Combine(dirRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Text = "录屏语音记录器";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(420, 292);
            Font = new Font("Microsoft YaHei UI", 9f);

            Label title = new Label();
            title.Text = "录屏语音记录器";
            title.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
            title.SetBounds(18, 12, 300, 30);
            Controls.Add(title);

            labStatus = new Label(); labStatus.Text = "就绪 · 录音设备 " + W.waveInGetNumDevs() + " 个"; labStatus.ForeColor = Color.DimGray;
            labStatus.SetBounds(18, 46, 380, 22); Controls.Add(labStatus);

            labTimer = new Label(); labTimer.Text = "00:00:00";
            labTimer.Font = new Font("Consolas", 22f, FontStyle.Bold);
            labTimer.SetBounds(18, 68, 260, 44); Controls.Add(labTimer);

            labTarget = new Label(); labTarget.Text = "目标：整屏（主显示器）";
            labTarget.ForeColor = Color.SteelBlue; labTarget.SetBounds(18, 114, 384, 20); Controls.Add(labTarget);

            btnToggle = new Button(); btnToggle.Text = "开始记录 (F9)";
            btnToggle.SetBounds(18, 138, 190, 40); btnToggle.Click += OnToggle; Controls.Add(btnToggle);

            btnOpen = new Button(); btnOpen.Text = "打开记录目录";
            btnOpen.SetBounds(216, 138, 186, 40); btnOpen.Click += OnOpen; Controls.Add(btnOpen);

            btnPick = new Button(); btnPick.Text = "选择窗口…";
            btnPick.SetBounds(18, 184, 186, 32); btnPick.Click += OnPick; Controls.Add(btnPick);

            btnOut = new Button(); btnOut.Text = "输出目录…";
            btnOut.SetBounds(216, 184, 186, 32); btnOut.Click += OnOut; Controls.Add(btnOut);

            labOut = new Label(); labOut.Text = "输出：" + dirRoot;
            labOut.ForeColor = Color.Gray; labOut.SetBounds(18, 222, 384, 18); Controls.Add(labOut);

            labHint = new Label();
            labHint.Text = "录制时隐藏到托盘；F9 停止，F10 手动打点。";
            labHint.ForeColor = Color.Gray; labHint.SetBounds(18, 242, 390, 20); Controls.Add(labHint);

            labDir = new Label(); labDir.Text = ""; labDir.ForeColor = Color.Gray;
            labDir.SetBounds(18, 262, 390, 18); Controls.Add(labDir);

            ui = new System.Windows.Forms.Timer(); ui.Interval = 400; ui.Tick += OnTick; ui.Start();

            tray = new NotifyIcon();
            tray.Icon = SystemIcons.Application;
            tray.Text = "录屏语音记录器";
            tray.Visible = false;
            ContextMenu cm = new ContextMenu();
            cm.MenuItems.Add("开始/停止 (F9)", new EventHandler(delegate(object s, EventArgs e) { OnToggle(s, e); }));
            cm.MenuItems.Add("打开记录目录", new EventHandler(OnOpen));
            cm.MenuItems.Add("打点 (F10)", new EventHandler(delegate(object s, EventArgs e) { if (eng.Running) eng.Mark(); }));
            cm.MenuItems.Add("选择窗口…", new EventHandler(OnPick));
            cm.MenuItems.Add("输出目录…", new EventHandler(OnOut));
            cm.MenuItems.Add("退出", new EventHandler(delegate(object s, EventArgs e) { CloseAll(); }));
            tray.ContextMenu = cm;
            tray.DoubleClick += delegate(object s, EventArgs e) { ShowMe(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            W.RegisterHotKey(Handle, 1, 0, 0x78);   // F9
            W.RegisterHotKey(Handle, 2, 0, 0x79);   // F10
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1) { OnToggle(null, null); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 2) { if (eng.Running) eng.Mark(); return; }
            base.WndProc(ref m);
        }

        void OnToggle(object s, EventArgs e)
        {
            if (!eng.Running)
            {
                try
                {
                    eng.Start(baseDir);
                    btnToggle.Text = "停止记录 (F9)";
                    labStatus.Text = "● 录制中";
                    labStatus.ForeColor = Color.IndianRed;
                    Hide(); tray.Visible = true;
                    tray.ShowBalloonTip(2000, "开始记录", "F9 停止。窗口已隐藏到托盘。", ToolTipIcon.Info);
                }
                catch (Exception ex)
                {
                    labStatus.Text = "启动失败：" + ex.Message;
                }
            }
            else
            {
                eng.Stop();
                tray.Visible = false;
                ShowMe();
                btnToggle.Text = "开始记录 (F9)";
                labStatus.Text = "已保存：" + baseDir;
                labStatus.ForeColor = Color.SeaGreen;
                labTimer.Text = Engine.Fmt((int)(eng.ElapsedMs / 1000));
                labDir.Text = "帧 " + eng.FrameCount + " / 语音 " + eng.SegmentCount + " 段";
                if (eng.AudioError.Length > 0) labStatus.Text = eng.AudioError;
                baseDir = Path.Combine(dirRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            }
        }

        void OnPick(object s, EventArgs e)
        {
            if (eng.Running) { MessageBox.Show("录制中不能换目标窗口，先按 F9 停止。", "录屏语音记录器"); return; }
            using (PickerForm f = new PickerForm())
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.Selected == null) return;
                if (f.Selected.Handle == IntPtr.Zero)
                {
                    eng.TargetHwnd = IntPtr.Zero;
                    eng.TargetTitle = "整屏";
                }
                else
                {
                    eng.TargetHwnd = f.Selected.Handle;
                    eng.TargetTitle = f.Selected.Title;
                }
                UpdateTargetLabel();
            }
        }

        void UpdateTargetLabel()
        {
            string t = eng.TargetHwnd == IntPtr.Zero ? "整屏（主显示器）" : eng.TargetTitle;
            if (t.Length > 26) t = t.Substring(0, 26) + "…";
            labTarget.Text = "目标：" + t;
        }

        void OnOut(object s, EventArgs e)
        {
            if (eng.Running) { MessageBox.Show("录制中不能改输出目录，先按 F9 停止。", "录屏语音记录器"); return; }
            using (FolderBrowserDialog f = new FolderBrowserDialog())
            {
                f.Description = "选择录屏记录的保存位置";
                f.SelectedPath = dirRoot;
                if (f.ShowDialog(this) != DialogResult.OK) return;
                dirRoot = f.SelectedPath;
                Cfg.SetRoot(dirRoot);
                baseDir = Path.Combine(dirRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                labOut.Text = "输出：" + dirRoot;
            }
        }

        void OnOpen(object s, EventArgs e)
        {
            string d = eng.Running ? eng.OutDir : baseDir;
            if (!Directory.Exists(d)) Directory.CreateDirectory(d);
            Process.Start("explorer.exe", "\"" + d + "\"");
        }

        void ShowMe()
        {
            Show(); WindowState = FormWindowState.Normal; Activate();
        }

        void OnTick(object s, EventArgs e)
        {
            if (eng.Running)
            {
                labTimer.Text = Engine.Fmt((int)(eng.ElapsedMs / 1000));
                labDir.Text = "帧 " + eng.FrameCount + " / 语音 " + eng.SegmentCount + " 段";
            }
        }

        void CloseAll()
        {
            if (eng.Running) eng.Stop();
            tray.Visible = false;
            W.UnregisterHotKey(Handle, 1);
            W.UnregisterHotKey(Handle, 2);
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            W.UnregisterHotKey(Handle, 1);
            W.UnregisterHotKey(Handle, 2);
            if (tray != null) tray.Visible = false;
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest")
            {
                int sec = args.Length > 1 ? int.Parse(args[1]) : 8;
                string dir = Path.Combine(Cfg.Root(), "selftest-" + DateTime.Now.ToString("HHmmss"));
                Engine e = new Engine();
                if (args.Length > 2 && args[2].Length > 0)
                {
                    WinTarget t = Win.FindByTitle(args[2]);
                    if (t != null) { e.TargetHwnd = t.Handle; e.TargetTitle = t.Title; }
                }
                e.Start(dir);
                Thread.Sleep(sec * 1000 / 2);
                e.Mark();
                Thread.Sleep(sec * 1000 / 2);
                e.Stop();
                StringBuilder log = new StringBuilder();
                log.AppendLine("dir=" + dir);
                log.AppendLine("devices=" + e.DeviceCount);
                log.AppendLine("frames=" + e.FrameCount);
                log.AppendLine("keyframes=" + e.KeyFrameCount);
                log.AppendLine("segments=" + e.SegmentCount);
                log.AppendLine("marks=" + e.MarkCount);
                log.AppendLine("black=" + e.BlackFrames);
                log.AppendLine("target=" + e.TargetTitle);
                log.AppendLine("hwnd=" + e.TargetHwnd.ToInt64());
                log.AppendLine("window_fail=" + e.WindowFailFrames);
                log.AppendLine("win_count=" + Win.List().Count);
                log.AppendLine("audio_error=" + e.AudioError);
                log.AppendLine("record_md=" + File.Exists(Path.Combine(dir, "记录.md")));
                log.AppendLine("timeline=" + (File.Exists(Path.Combine(dir, "timeline.jsonl")) ? new FileInfo(Path.Combine(dir, "timeline.jsonl")).Length : 0));
                File.WriteAllText(Path.Combine(Cfg.Root(), "selftest.log"), log.ToString(), Encoding.UTF8);
                return;
            }
            Application.EnableVisualStyles();
            Application.Run(new MainForm());
        }
    }
}
