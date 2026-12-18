using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("outerbench")]
[assembly: System.Reflection.AssemblyProduct("outerbench")]
[assembly: System.Reflection.AssemblyDescription("Contiguous outer-area disk speed benchmark")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion(OuterBench.VersionTag)]

// outerbench - create a contiguous test file in the outermost free area of a volume
// and measure sequential read/write speed with unbuffered I/O.
//
// Usage:
//   outerbench [<drive> [<sizeGB>]] [options]
//     defaults: drive = E:, sizeGB = 1  (running with no arguments tests E: 1)
//     <drive>       E: or E:\
//     <sizeGB>      test file size, e.g. 5
//     --max-lcn N   only accept free runs starting within the first N% of the volume (default 95)
//     --lcn HEX     force target start LCN
//     --member-count N  RAID0 member disk count used to normalize speed (default 3)
//     --runs N      measured runs per test (default 5; one warm-up run is discarded,
//                   min and max are dropped before averaging when N >= 3)
//     --thresholds F threshold CSV (default: outerbench_thresholds.csv beside the exe,
//                   falls back to embedded defaults)
//     --sweep       measure at each --step% position of the volume (default step 10:
//                   10,20,...,90); each position picks the nearest free run
//     --step N      sweep interval in percent (default 10)
//     --scan        only print free-space layout, no writes (still needs admin for the bitmap)
//     --keep        keep the test file
//
// Output is mirrored to result\<yyyyMMdd-HHmmss>_outerbench_<drive>_<sizeGB>[ _sweep|_scan ].txt
// beside the executable.
//
// Exit codes: 0 = PASS (or --scan / --help), 1 = FAIL, 2 = INCONCLUSIVE / error.
//
// Requires administrator privileges.

class OuterBench
{
    public const string VersionTag = "v1.0.0";

    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_SHARE_WRITE = 2;
    const uint CREATE_ALWAYS = 2;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    const uint MEM_COMMIT = 0x1000;
    const uint MEM_RESERVE = 0x2000;
    const uint PAGE_READWRITE = 0x04;
    const uint MEM_RELEASE = 0x8000;
    const int ERROR_MORE_DATA = 234;

    const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;
    const uint FSCTL_GET_RETRIEVAL_POINTERS = 0x00090073;
    const uint FSCTL_MOVE_FILE = 0x00090074;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec,
        uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle h, IntPtr buf, uint n, out uint read, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, IntPtr buf, uint n, out uint written, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long np, uint method);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEndOfFile(SafeFileHandle h);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileSizeEx(SafeFileHandle h, out long size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint prot);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize,
        IntPtr outBuf, uint outSize, out uint ret, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceW(string root, out uint spc, out uint bps,
        out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceExW(string root, out ulong freeAvail,
        out ulong totalBytes, out ulong totalFree);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateEventW(IntPtr sec, bool manual, bool initial, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ResetEvent(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(SafeFileHandle h, ref OVERLAPPED ov, out uint transferred, bool wait);

    [StructLayout(LayoutKind.Sequential)]
    struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public int Offset;
        public int OffsetHigh;
        public IntPtr hEvent;
    }

    class Extent
    {
        public long Vcn;
        public long Lcn;
        public long Len;
    }

    class RunTracker
    {
        public long Start = -1;
        public long Len;
        public long BestLcn = -1;
        public long BestLen;
        public List<long[]> Runs = new List<long[]>();
        long minClusters, maxLcn, reportMin;
        int maxRuns;
        public bool StopWhenFound;
        public bool Done;

        public RunTracker(long minC, long maxL, long repMin, int maxR, bool stop)
        {
            minClusters = minC; maxLcn = maxL; reportMin = repMin; maxRuns = maxR; StopWhenFound = stop;
        }

        public void Free(long lcn, long count)
        {
            if (Len == 0) Start = lcn;
            Len += count;
            if (StopWhenFound && BestLcn < 0 && Len >= minClusters && Start <= maxLcn)
            {
                BestLcn = Start; BestLen = Len; Done = true;
            }
        }

        public void Cut()
        {
            if (Len > 0)
            {
                if (BestLcn < 0 && Len >= minClusters && Start <= maxLcn) { BestLcn = Start; BestLen = Len; }
                if (Len >= reportMin && Runs.Count < maxRuns) Runs.Add(new long[] { Start, Len });
            }
            Len = 0; Start = -1;
        }
    }

    class ThresholdRow
    {
        public double SegMaxPct;
        public double WriteQd1;
        public double WriteContigQd8;
        public double ReadQd1;
        public double ReadQd8;
    }

    static ThresholdRow[] DefaultThresholds()
    {
        double[][] t = new double[][]
        {
            new double[] { 10, 195, 205, 210, 215 },
            new double[] { 20, 190, 195, 205, 205 },
            new double[] { 30, 180, 190, 195, 200 },
            new double[] { 40, 175, 180, 185, 190 },
            new double[] { 50, 165, 170, 180, 180 },
            new double[] { 60, 160, 165, 170, 170 },
            new double[] { 70, 145, 155, 160, 160 },
            new double[] { 80, 140, 140, 150, 145 },
            new double[] { 90, 115, 115, 125, 125 },
            new double[] { 100, 105, 105, 115, 115 }
        };
        ThresholdRow[] rows = new ThresholdRow[t.Length];
        for (int i = 0; i < t.Length; i++)
        {
            ThresholdRow r = new ThresholdRow();
            r.SegMaxPct = t[i][0];
            r.WriteQd1 = t[i][1];
            r.WriteContigQd8 = t[i][2];
            r.ReadQd1 = t[i][3];
            r.ReadQd8 = t[i][4];
            rows[i] = r;
        }
        return rows;
    }

    static ThresholdRow[] LoadThresholds(string path, out string error)
    {
        error = null;
        try
        {
            List<ThresholdRow> rows = new List<ThresholdRow>();
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] p = line.Split(',');
                double[] v = new double[5];
                bool numeric = p.Length >= 5;
                if (numeric)
                {
                    for (int i = 0; i < 5; i++)
                    {
                        if (!double.TryParse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]))
                        {
                            numeric = false;
                            break;
                        }
                    }
                }
                if (!numeric)
                {
                    if (rows.Count == 0) continue;
                    error = "invalid line: " + line;
                    return null;
                }
                ThresholdRow r = new ThresholdRow();
                r.SegMaxPct = v[0];
                r.WriteQd1 = v[1];
                r.WriteContigQd8 = v[2];
                r.ReadQd1 = v[3];
                r.ReadQd8 = v[4];
                rows.Add(r);
            }
            if (rows.Count != 10) { error = "expected 10 rows, got " + rows.Count; return null; }
            double prev = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                ThresholdRow r = rows[i];
                if (r.SegMaxPct <= prev || r.WriteQd1 < 0 || r.WriteContigQd8 < 0 || r.ReadQd1 < 0 || r.ReadQd8 < 0)
                {
                    error = "invalid thresholds on row " + (i + 1);
                    return null;
                }
                prev = r.SegMaxPct;
            }
            if (Math.Abs(rows[rows.Count - 1].SegMaxPct - 100.0) > 0.0001)
            {
                error = "last segment must end at 100";
                return null;
            }
            return rows.ToArray();
        }
        catch (Exception e)
        {
            error = e.Message;
            return null;
        }
    }

    static void Usage()
    {
        Console.WriteLine("outerbench - create a contiguous test file in the outermost free area and measure read/write speed");
        Console.WriteLine();
        Console.WriteLine("Usage: outerbench [<drive> [<sizeGB>]] [options]");
        Console.WriteLine("  defaults: drive = E:, sizeGB = 1 (outerbench.exe alone runs E: 1)");
        Console.WriteLine("  <drive>       E:  or  E:\\");
        Console.WriteLine("  <sizeGB>      test file size in GB, e.g. 5");
        Console.WriteLine("  --max-lcn N   only accept free runs starting within the first N% of the volume (default 95)");
        Console.WriteLine("  --lcn HEX     force target start LCN");
        Console.WriteLine("  --member-count N  RAID0 member disk count used to normalize speed (default 3)");
        Console.WriteLine("  --runs N      measured runs per test (default 5; warm-up discarded, min/max dropped)");
        Console.WriteLine("  --thresholds F threshold CSV (default: outerbench_thresholds.csv beside the exe)");
        Console.WriteLine("  --sweep       measure at every --step% position (default 10,20,...,90)");
        Console.WriteLine("  --step N      sweep interval in percent (default 10)");
        Console.WriteLine("  --scan        only report free-space layout, do not write");
        Console.WriteLine("  --keep        keep the test file");
        Console.WriteLine("  --help, -h    show this help");
        Console.WriteLine("  --version, -v show version tag");
        Console.WriteLine();
        Console.WriteLine("Output is also saved to result\\<date>-<time>_outerbench_<drive>_<size>_...txt beside the exe.");
        Console.WriteLine();
        Console.WriteLine("Requires administrator privileges.");
    }

    class TeeWriter : TextWriter
    {
        readonly TextWriter console;
        readonly TextWriter file;
        readonly object gate = new object();

        public TeeWriter(TextWriter c, TextWriter f)
        {
            console = c;
            file = f;
        }

        public override Encoding Encoding { get { return console.Encoding; } }

        public override void Write(char value)
        {
            lock (gate) { console.Write(value); file.Write(value); }
        }

        public override void Write(string value)
        {
            lock (gate) { console.Write(value); file.Write(value); }
        }

        public override void WriteLine()
        {
            lock (gate) { console.WriteLine(); file.WriteLine(); }
        }

        public override void WriteLine(string value)
        {
            lock (gate) { console.WriteLine(value); file.WriteLine(value); }
        }

        public override void Flush()
        {
            lock (gate) { console.Flush(); file.Flush(); }
        }
    }

    class Options
    {
        public string Drive = "E:";
        public double Gb = 1;
        public double MaxPct = 95;
        public int RunCount = 5;
        public int MemberCount = 3;
        public bool Keep;
        public bool ScanOnly;
        public bool Sweep;
        public double StepPct = 10;
        public long ForceLcn = -1;
        public string ThresholdPath;
    }

    static bool IsOptionValue(string[] args, int i, out string error)
    {
        error = null;
        if (i + 1 >= args.Length)
        {
            error = "missing value for " + args[i];
            return false;
        }
        return true;
    }

    static bool ParseDouble(string name, string text, out double value, out string error)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            error = "invalid value for " + name + ": " + text;
            return false;
        }
        error = null;
        return true;
    }

    static bool ParseInt(string name, string text, out int value, out string error)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = "invalid value for " + name + ": " + text;
            return false;
        }
        error = null;
        return true;
    }

    static bool ParseOptions(string[] args, out Options opt, out string error)
    {
        opt = new Options();
        error = null;
        int positional = 0;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("-"))
            {
                string v;
                switch (a)
                {
                    case "--max-lcn":
                        if (!IsOptionValue(args, i, out error)) return false;
                        if (!ParseDouble(a, args[++i], out opt.MaxPct, out error)) return false;
                        break;
                    case "--keep": opt.Keep = true; break;
                    case "--scan": opt.ScanOnly = true; break;
                    case "--sweep": opt.Sweep = true; break;
                    case "--step":
                        if (!IsOptionValue(args, i, out error)) return false;
                        if (!ParseDouble(a, args[++i], out opt.StepPct, out error)) return false;
                        break;
                    case "--runs":
                        if (!IsOptionValue(args, i, out error)) return false;
                        if (!ParseInt(a, args[++i], out opt.RunCount, out error)) return false;
                        break;
                    case "--member-count":
                        if (!IsOptionValue(args, i, out error)) return false;
                        if (!ParseInt(a, args[++i], out opt.MemberCount, out error)) return false;
                        break;
                    case "--thresholds":
                        if (!IsOptionValue(args, i, out error)) return false;
                        opt.ThresholdPath = args[++i];
                        break;
                    case "--lcn":
                        if (!IsOptionValue(args, i, out error)) return false;
                        v = args[++i];
                        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) v = v.Substring(2);
                        try { opt.ForceLcn = Convert.ToInt64(v, 16); }
                        catch (Exception)
                        {
                            error = "invalid value for --lcn: " + args[i];
                            return false;
                        }
                        break;
                    default:
                        error = "unknown option: " + a;
                        return false;
                }
            }
            else if (positional == 0)
            {
                string d = a.TrimEnd('\\');
                if (!d.EndsWith(":")) d += ":";
                opt.Drive = d;
                positional++;
            }
            else if (positional == 1)
            {
                if (!ParseDouble("<sizeGB>", a, out opt.Gb, out error)) return false;
                positional++;
            }
            else
            {
                error = "unexpected argument: " + a;
                return false;
            }
        }
        if (!(opt.Gb > 0)) { error = "<sizeGB> must be > 0"; return false; }
        if (opt.RunCount < 1) { error = "--runs must be >= 1"; return false; }
        if (opt.MemberCount < 1) { error = "--member-count must be >= 1"; return false; }
        if (opt.Sweep && (opt.StepPct <= 0 || opt.StepPct >= 100))
        {
            error = "--step must be between 0 and 100";
            return false;
        }
        if (opt.Sweep && (opt.ForceLcn >= 0 || opt.ScanOnly))
        {
            error = "--sweep cannot be combined with --lcn or --scan";
            return false;
        }
        return true;
    }

    static StreamWriter OpenResultLog(Options opt, out string path)
    {
        path = null;
        try
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "result");
            Directory.CreateDirectory(dir);
            string drive = opt.Drive.TrimEnd(':');
            string size = opt.Gb == Math.Floor(opt.Gb)
                ? opt.Gb.ToString("0", CultureInfo.InvariantCulture) + "GB"
                : opt.Gb.ToString("0.###", CultureInfo.InvariantCulture) + "GB";
            string mode = opt.Sweep ? "_sweep" : (opt.ScanOnly ? "_scan" : "");
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string baseName = stamp + "_outerbench_" + drive + "_" + size + mode;
            path = Path.Combine(dir, baseName + ".txt");
            for (int n = 2; File.Exists(path); n++)
                path = Path.Combine(dir, baseName + "_" + n + ".txt");
            StreamWriter sw = new StreamWriter(path, false, new UTF8Encoding(false));
            sw.NewLine = "\r\n";
            sw.AutoFlush = true;
            return sw;
        }
        catch (Exception e)
        {
            path = null;
            Console.WriteLine("warning: cannot create result log: " + e.Message);
            return null;
        }
    }

    static SafeFileHandle Open(string path, uint access, uint disp, uint flags)
    {
        SafeFileHandle h = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
            disp, FILE_ATTRIBUTE_NORMAL | flags, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Exception(string.Format("open {0} failed: {1}", path, Marshal.GetLastWin32Error()));
        return h;
    }

    static void Seek(SafeFileHandle h, long pos)
    {
        long np;
        if (!SetFilePointerEx(h, pos, out np, 0))
            throw new Exception("SetFilePointerEx failed: " + Marshal.GetLastWin32Error());
    }

    static IntPtr Alloc(int block)
    {
        IntPtr p = VirtualAlloc(IntPtr.Zero, (UIntPtr)block, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (p == IntPtr.Zero) throw new Exception("VirtualAlloc failed");
        for (int i = 0; i < block; i += 8)
            Marshal.WriteInt64(p, i, unchecked((long)0xA5A5A5A5A5A5A5A5));
        return p;
    }

    static void CreateSized(string path, long size)
    {
        SafeFileHandle h = Open(path, GENERIC_WRITE, CREATE_ALWAYS, 0);
        Seek(h, size);
        if (!SetEndOfFile(h)) throw new Exception("SetEndOfFile failed: " + Marshal.GetLastWin32Error());
        h.Close();
    }

    static List<Extent> GetExtents(SafeFileHandle fh, long clusterSize)
    {
        long fsize;
        GetFileSizeEx(fh, out fsize);
        long fileClusters = (fsize + clusterSize - 1) / clusterSize;

        List<Extent> list = new List<Extent>();
        IntPtr inb = Marshal.AllocHGlobal(8);
        IntPtr outb = Marshal.AllocHGlobal(65536);
        long vcn = 0;
        while (true)
        {
            Marshal.WriteInt64(inb, 0, vcn);
            uint ret;
            if (!DeviceIoControl(fh, FSCTL_GET_RETRIEVAL_POINTERS, inb, 8, outb, 65536, out ret, IntPtr.Zero))
                break;
            uint cnt = (uint)Marshal.ReadInt32(outb, 0);
            long cur = Marshal.ReadInt64(outb, 8);
            if (cnt == 0) break;
            for (int i = 0; i < cnt; i++)
            {
                long next = Marshal.ReadInt64(outb, 16 + i * 16);
                long lcn = Marshal.ReadInt64(outb, 24 + i * 16);
                if (next == 0 || next > fileClusters) next = fileClusters;
                Extent e = new Extent();
                e.Vcn = cur;
                e.Lcn = lcn;
                e.Len = next - cur;
                if (e.Len > 0) list.Add(e);
                cur = next;
                if (cur >= fileClusters) { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); return list; }
            }
            vcn = cur;
        }
        Marshal.FreeHGlobal(inb);
        Marshal.FreeHGlobal(outb);
        return list;
    }

    static bool MoveExtents(SafeFileHandle vh, SafeFileHandle fh, List<Extent> exts, long baseLcn)
    {
        bool ok = true;
        foreach (Extent e in exts)
        {
            if (e.Lcn < 0) continue;
            IntPtr mv = Marshal.AllocHGlobal(32);
            for (int k = 0; k < 32; k += 8) Marshal.WriteInt64(mv, k, 0);
            Marshal.WriteIntPtr(mv, 0, fh.DangerousGetHandle());
            Marshal.WriteInt64(mv, 8, e.Vcn);
            Marshal.WriteInt64(mv, 16, baseLcn + e.Vcn);
            Marshal.WriteInt32(mv, 24, (int)e.Len);
            uint br;
            if (!DeviceIoControl(vh, FSCTL_MOVE_FILE, mv, 32, IntPtr.Zero, 0, out br, IntPtr.Zero))
            {
                Console.WriteLine("  move vcn=0x{0:X} -> lcn=0x{1:X} len=0x{2:X} failed: {3}",
                    e.Vcn, baseLcn + e.Vcn, e.Len, Marshal.GetLastWin32Error());
                ok = false;
            }
            Marshal.FreeHGlobal(mv);
        }
        return ok;
    }

    static void ScanBitmap(SafeFileHandle vh, long totalClusters, long clusterSize,
        long minClusters, long maxLcn, int maxRuns, bool stopWhenFound, bool collectRuns,
        long reportMin, bool quiet,
        out long bestLcn, out long bestLen, out List<long[]> runs)
    {
        const int outSize = 16 + (4 << 20);
        IntPtr inb = Marshal.AllocHGlobal(8);
        IntPtr outb = Marshal.AllocHGlobal(outSize);
        RunTracker t = new RunTracker(minClusters, maxLcn, collectRuns ? reportMin : long.MaxValue,
            maxRuns, stopWhenFound);

        Marshal.WriteInt64(inb, 0, 0);
        uint r0;
        bool ok0 = DeviceIoControl(vh, FSCTL_GET_VOLUME_BITMAP, inb, 8, outb, outSize, out r0, IntPtr.Zero);
        if (!ok0 && Marshal.GetLastWin32Error() != ERROR_MORE_DATA)
        {
            Console.WriteLine("FSCTL_GET_VOLUME_BITMAP failed: {0} (run as administrator)", Marshal.GetLastWin32Error());
            bestLcn = -1; bestLen = 0; runs = t.Runs;
            Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb);
            return;
        }
        // LCN 0 always holds the NTFS boot sector, so calibrate the bit meaning.
        bool oneMeansUsed = (Marshal.ReadByte(outb, 16) & 1) == 1;
        byte freeByte = oneMeansUsed ? (byte)0x00 : (byte)0xFF;
        byte usedByte = oneMeansUsed ? (byte)0xFF : (byte)0x00;

        long lcn = 0;
        bool first = true;
        while (lcn < totalClusters && !t.Done)
        {
            Marshal.WriteInt64(inb, 0, lcn);
            uint ret;
            bool ok = DeviceIoControl(vh, FSCTL_GET_VOLUME_BITMAP, inb, 8, outb, outSize, out ret, IntPtr.Zero);
            int err = Marshal.GetLastWin32Error();
            if (!ok && err != ERROR_MORE_DATA) break;
            long bStart = Marshal.ReadInt64(outb, 0);
            long reportedBits = Marshal.ReadInt64(outb, 8);
            long avail = outSize - 16;
            long bitmapBytes = (reportedBits + 7) / 8;
            if (first)
            {
                if (!quiet)
                    Console.WriteLine("  [bitmap] {0:N1} MB total, reading {1:N1} MB per chunk",
                        bitmapBytes / 1048576.0, avail / 1048576.0);
                first = false;
            }
            if (bitmapBytes <= 0) break;
            if (bitmapBytes > avail) bitmapBytes = avail;
            long bSize = bitmapBytes;
            byte[] buf = new byte[bSize];
            Marshal.Copy((IntPtr)((long)outb + 16), buf, 0, (int)bSize);
            for (long i = 0; i < bSize && !t.Done; i++)
            {
                byte b = buf[i];
                long baseC = bStart + i * 8;
                if (baseC >= totalClusters) break;
                if (b == freeByte) { t.Free(baseC, 8); continue; }
                if (b == usedByte) { t.Cut(); continue; }
                for (int bit = 0; bit < 8; bit++)
                {
                    long c = baseC + bit;
                    if (c >= totalClusters) break;
                    bool used = (((b >> bit) & 1) == 1) == oneMeansUsed;
                    if (used) t.Cut(); else t.Free(c, 1);
                }
            }
            long nextLcn = bStart + bSize * 8;
            if (nextLcn <= lcn) break;
            lcn = nextLcn;
        }
        t.Cut();
        bestLcn = t.BestLcn;
        bestLen = t.BestLen;
        runs = t.Runs;
        Marshal.FreeHGlobal(inb);
        Marshal.FreeHGlobal(outb);
    }

    static long FindSweepStart(SafeFileHandle vh, long totalClusters, long clusterSize,
        long minClusters, long targetLcn)
    {
        long bestLcn = -1;
        long bestDist = long.MaxValue;
        List<long[]> runs;
        long dummyLcn, dummyLen;
        ScanBitmap(vh, totalClusters, clusterSize, minClusters, totalClusters, int.MaxValue,
            false, true, minClusters, true, out dummyLcn, out dummyLen, out runs);
        foreach (long[] r in runs)
        {
            long maxStart = r[0] + r[1] - minClusters;
            long cand = targetLcn < r[0] ? r[0] : (targetLcn > maxStart ? maxStart : targetLcn);
            long dist = Math.Abs(cand - targetLcn);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestLcn = cand;
            }
        }
        return bestLcn;
    }

    static void RunAllMeasurements(string file, long size, int runCount,
        out double writeQd1, out double writeContigQd8, out double readQd1, out double readQd8)
    {
        Console.WriteLine("Write (unbuffered, write-through):");
        writeQd1 = Measure("WRITE streams", 1, runCount, delegate { return WriteStreamsRun(file, size, 1 << 20, 1); });
        //double writeStreamsQd8 = Measure("WRITE streams", 8, runCount, delegate { return WriteStreamsRun(file, size, 1 << 20, 8); });
        writeContigQd8 = Measure("WRITE contig", 8, runCount, delegate { return OverlappedWriteRun(file, 0, size, 1 << 20, 8); });
        Thread.Sleep(2000);
        Console.WriteLine("Read (unbuffered, overlapped):");
        readQd1 = Measure("READ", 1, runCount, delegate { return OverlappedReadRun(file, 0, size, 1 << 20, 1); });
        readQd8 = Measure("READ", 8, runCount, delegate { return OverlappedReadRun(file, 0, size, 1 << 20, 8); });
    }

    static double WriteStreamsRun(string path, long size, int block, int qd)
    {
        long region = size / qd / block * block;
        IntPtr[] bufs = new IntPtr[qd];
        for (int t = 0; t < qd; t++) bufs[t] = Alloc(block);
        long[] doneArr = new long[qd];
        Thread[] ts = new Thread[qd];
        for (int t = 0; t < qd; t++)
        {
            int idx = t;
            ts[t] = new Thread(delegate()
            {
                SafeFileHandle h = null;
                try
                {
                    h = Open(path, GENERIC_WRITE, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH);
                    Seek(h, (long)idx * region);
                    long done = 0;
                    uint wrote = 0;
                    while (done < region)
                    {
                        int n = (int)Math.Min((long)block, region - done);
                        if (!WriteFile(h, bufs[idx], (uint)n, out wrote, IntPtr.Zero)) break;
                        if (wrote == 0) break;
                        done += wrote;
                    }
                    doneArr[idx] = done;
                }
                catch (Exception e) { Console.WriteLine("  err: " + e.Message); }
                finally
                {
                    if (h != null) h.Close();
                }
            });
        }
        Stopwatch sw = Stopwatch.StartNew();
        foreach (Thread t in ts) t.Start();
        foreach (Thread t in ts) t.Join();
        sw.Stop();
        for (int t = 0; t < qd; t++) VirtualFree(bufs[t], UIntPtr.Zero, MEM_RELEASE);
        long total = 0;
        for (int t = 0; t < qd; t++) total += doneArr[t];
        return total / 1048576.0 / sw.Elapsed.TotalSeconds;
    }

    static double Measure(string label, int qd, int runs, Func<double> run)
    {
        run();
        double[] vals = new double[runs];
        for (int i = 0; i < runs; i++) vals[i] = run();
        double result;
        if (runs == 1) result = vals[0];
        else if (runs == 2) result = (vals[0] + vals[1]) / 2.0;
        else
        {
            Array.Sort(vals);
            double sum = 0;
            for (int i = 1; i < runs - 1; i++) sum += vals[i];
            result = sum / (runs - 2);
        }
        Console.WriteLine("  {0,-14} 1MB block, qd={1,-3} {2,8:F1} MB/s", label, qd, result);
        return result;
    }

    static int Qualify(ThresholdRow[] rows, double placementPct, bool contiguous, int memberCount,
        double writeQd1, double writeContigQd8, double readQd1, double readQd8)
    {
        if (placementPct < 0 || !contiguous)
        {
            Console.WriteLine();
            Console.WriteLine("Qualification: INCONCLUSIVE ({0})",
                !contiguous ? "test file is not physically contiguous" : "placement unavailable");
            Console.WriteLine("Result: INCONCLUSIVE");
            return 2;
        }
        if (!(writeQd1 > 0) || !(writeContigQd8 > 0) || !(readQd1 > 0) || !(readQd8 > 0))
        {
            Console.WriteLine();
            Console.WriteLine("Qualification: INCONCLUSIVE (measurement failed)");
            Console.WriteLine("Result: INCONCLUSIVE");
            return 2;
        }
        int idx = rows.Length - 1;
        for (int i = 0; i < rows.Length; i++)
        {
            if (placementPct < rows[i].SegMaxPct) { idx = i; break; }
        }
        ThresholdRow row = rows[idx];
        double lo = idx == 0 ? 0 : rows[idx - 1].SegMaxPct;
        double wQd1 = writeQd1 / memberCount;
        double wContig = writeContigQd8 / memberCount;
        double rQd1 = readQd1 / memberCount;
        double rQd8 = readQd8 / memberCount;
        bool p1 = wQd1 >= row.WriteQd1;
        bool p2 = wContig >= row.WriteContigQd8;
        bool p3 = rQd1 >= row.ReadQd1;
        bool p4 = rQd8 >= row.ReadQd8;
        bool pass = p1 && p2 && p3 && p4;
        Console.WriteLine();
        Console.WriteLine("Qualification: segment {0:F0}-{1:F0}%  member-count={2}{3}", lo, row.SegMaxPct,
            memberCount, idx >= 8 ? "  (extrapolated threshold)" : "");
        Console.WriteLine("  {0,-20} {1,8:F1} MB/s/disk (raw {2,8:F1})  >= {3,6:F1}  {4}", "WRITE streams qd=1", wQd1, writeQd1, row.WriteQd1, p1 ? "PASS" : "FAIL");
        Console.WriteLine("  {0,-20} {1,8:F1} MB/s/disk (raw {2,8:F1})  >= {3,6:F1}  {4}", "WRITE contig qd=8", wContig, writeContigQd8, row.WriteContigQd8, p2 ? "PASS" : "FAIL");
        Console.WriteLine("  {0,-20} {1,8:F1} MB/s/disk (raw {2,8:F1})  >= {3,6:F1}  {4}", "READ qd=1", rQd1, readQd1, row.ReadQd1, p3 ? "PASS" : "FAIL");
        Console.WriteLine("  {0,-20} {1,8:F1} MB/s/disk (raw {2,8:F1})  >= {3,6:F1}  {4}", "READ qd=8", rQd8, readQd8, row.ReadQd8, p4 ? "PASS" : "FAIL");
        Console.WriteLine("Result: {0}", pass ? "PASS" : "FAIL");
        return pass ? 0 : 1;
    }

    static double OverlappedReadRun(string path, long start, long bytes, int block, int qd)
    {
        SafeFileHandle h = Open(path, GENERIC_READ, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED);
        int ovSize = Marshal.SizeOf(typeof(OVERLAPPED));
        int offOffset = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "Offset");
        int offOffsetHigh = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "OffsetHigh");
        int offEvent = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "hEvent");
        IntPtr ovMem = Marshal.AllocHGlobal(ovSize * qd);
        IntPtr[] bufs = new IntPtr[qd];
        IntPtr[] evs = new IntPtr[qd];
        for (int i = 0; i < qd; i++)
        {
            bufs[i] = Alloc(block);
            evs[i] = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);
            IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
            for (int k = 0; k < ovSize; k += 8) Marshal.WriteInt64(p, k, 0);
            Marshal.WriteIntPtr(p, offEvent, evs[i]);
        }

        long total = 0;
        long pos = start;
        long limit = start + bytes - (long)qd * block;
        Stopwatch sw = Stopwatch.StartNew();
        while (pos <= limit)
        {
            for (int i = 0; i < qd; i++)
            {
                ResetEvent(evs[i]);
                long off = pos + (long)i * block;
                IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
                Marshal.WriteInt32(p, offOffset, (int)(off & 0xFFFFFFFF));
                Marshal.WriteInt32(p, offOffsetHigh, (int)(off >> 32));
                uint got;
                ReadFile(h, bufs[i], (uint)block, out got, p);
            }
            WaitForMultipleObjects((uint)qd, evs, true, 0xFFFFFFFF);
            for (int i = 0; i < qd; i++)
            {
                IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
                OVERLAPPED o = (OVERLAPPED)Marshal.PtrToStructure(p, typeof(OVERLAPPED));
                uint tr;
                if (GetOverlappedResult(h, ref o, out tr, false)) total += tr;
            }
            pos += (long)qd * block;
        }
        sw.Stop();
        for (int i = 0; i < qd; i++) { CloseHandle(evs[i]); VirtualFree(bufs[i], UIntPtr.Zero, MEM_RELEASE); }
        Marshal.FreeHGlobal(ovMem);
        h.Close();
        return total / 1048576.0 / sw.Elapsed.TotalSeconds;
    }

    static double OverlappedWriteRun(string path, long start, long bytes, int block, int qd)
    {
        SafeFileHandle h = Open(path, GENERIC_WRITE, OPEN_EXISTING,
            FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH | FILE_FLAG_OVERLAPPED);
        int ovSize = Marshal.SizeOf(typeof(OVERLAPPED));
        int offOffset = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "Offset");
        int offOffsetHigh = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "OffsetHigh");
        int offEvent = (int)Marshal.OffsetOf(typeof(OVERLAPPED), "hEvent");
        IntPtr ovMem = Marshal.AllocHGlobal(ovSize * qd);
        IntPtr[] bufs = new IntPtr[qd];
        IntPtr[] evs = new IntPtr[qd];
        for (int i = 0; i < qd; i++)
        {
            bufs[i] = Alloc(block);
            evs[i] = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);
            IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
            for (int k = 0; k < ovSize; k += 8) Marshal.WriteInt64(p, k, 0);
            Marshal.WriteIntPtr(p, offEvent, evs[i]);
        }

        long total = 0;
        long pos = start;
        long limit = start + bytes - (long)qd * block;
        Stopwatch sw = Stopwatch.StartNew();
        while (pos <= limit)
        {
            for (int i = 0; i < qd; i++)
            {
                ResetEvent(evs[i]);
                long off = pos + (long)i * block;
                IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
                Marshal.WriteInt32(p, offOffset, (int)(off & 0xFFFFFFFF));
                Marshal.WriteInt32(p, offOffsetHigh, (int)(off >> 32));
                uint wrote;
                WriteFile(h, bufs[i], (uint)block, out wrote, p);
            }
            WaitForMultipleObjects((uint)qd, evs, true, 0xFFFFFFFF);
            for (int i = 0; i < qd; i++)
            {
                IntPtr p = (IntPtr)((long)ovMem + (long)i * ovSize);
                OVERLAPPED o = (OVERLAPPED)Marshal.PtrToStructure(p, typeof(OVERLAPPED));
                uint tr;
                if (GetOverlappedResult(h, ref o, out tr, false)) total += tr;
            }
            pos += (long)qd * block;
        }
        sw.Stop();
        for (int i = 0; i < qd; i++) { CloseHandle(evs[i]); VirtualFree(bufs[i], UIntPtr.Zero, MEM_RELEASE); }
        Marshal.FreeHGlobal(ovMem);
        h.Close();
        return total / 1048576.0 / sw.Elapsed.TotalSeconds;
    }

    static int RunSweep(SafeFileHandle vh, string root, long totalClusters, long clusterSize,
        long minClusters, double gb, int runCount, int memberCount, double stepPct,
        ThresholdRow[] thresholds, bool keep)
    {
        string sweepFile = root + "__outerbench_tmp.bin";
        if (File.Exists(sweepFile)) File.Delete(sweepFile);
        long sweepSize = minClusters * clusterSize;
        CreateSized(sweepFile, sweepSize);
        Console.WriteLine("Sweep: {0} GB file at every {1:F1}% of volume (nearest free run per target)", gb, stepPct);
        Console.WriteLine();

        List<string> summary = new List<string>();
        int worst = 0;
        for (double pct = stepPct; pct < 100.0 - 1e-9; pct += stepPct)
        {
            long targetLcn = (long)Math.Round(totalClusters * pct / 100.0);
            if (targetLcn > totalClusters - minClusters) targetLcn = totalClusters - minClusters;
            long startLcn = FindSweepStart(vh, totalClusters, clusterSize, minClusters, targetLcn);
            Console.WriteLine("---- Target {0:F1}%  target LCN 0x{1:X} ----", pct, targetLcn);
            if (startLcn < 0)
            {
                Console.WriteLine("  no free run of {0} GB found; skipped.", gb);
                Console.WriteLine("Result: INCONCLUSIVE");
                summary.Add(string.Format("  {0,5:F0}%       n/a              n/a       n/a       n/a       n/a  INCONCLUSIVE", pct));
                if (worst < 2) worst = 2;
                continue;
            }

            SafeFileHandle fh = Open(sweepFile, GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING, 0);
            List<Extent> exts = GetExtents(fh, clusterSize);
            int before = exts.Count;
            MoveExtents(vh, fh, exts, startLcn);
            exts = GetExtents(fh, clusterSize);
            fh.Close();

            bool contiguous = exts.Count > 0;
            long expect = exts.Count > 0 ? exts[0].Lcn : 0;
            for (int i = 0; i < exts.Count; i++)
            {
                if (exts[i].Lcn != expect) { contiguous = false; break; }
                expect = exts[i].Lcn + exts[i].Len;
            }
            long actualLcn = exts.Count > 0 ? exts[0].Lcn : -1;
            double placementPct = actualLcn >= 0 ? actualLcn * 100.0 / totalClusters : -1;
            Console.WriteLine("Placement: LCN 0x{0:X}  ({1:F2}% of volume)  extents {2} -> {3}  physically contiguous: {4}",
                actualLcn, placementPct, before, exts.Count, contiguous);
            if (actualLcn != startLcn)
                Console.WriteLine("  note: file was not moved to target LCN 0x{0:X}; using actual placement.", startLcn);
            if (!contiguous)
                Console.WriteLine("WARNING: file is not contiguous; qualification will be INCONCLUSIVE.");
            Console.WriteLine();

            double wQd1, wContigQd8, rQd1, rQd8;
            RunAllMeasurements(sweepFile, sweepSize, runCount, out wQd1, out wContigQd8, out rQd1, out rQd8);
            int verdict = Qualify(thresholds, placementPct, contiguous, memberCount, wQd1, wContigQd8, rQd1, rQd8);
            string verdictLabel = verdict == 0 ? "PASS" : (verdict == 1 ? "FAIL" : "INCONCLUSIVE");
            summary.Add(string.Format("  {0,5:F0}%  {1,7:F2}%  0x{2:X10}  {3,8:F1}  {4,10:F1}  {5,8:F1}  {6,8:F1}  {7}",
                pct, placementPct, actualLcn, wQd1, wContigQd8, rQd1, rQd8, verdictLabel));
            if (verdict > worst) worst = verdict;
            Console.WriteLine();
        }

        Console.WriteLine("Sweep summary ({0} GB, member-count={1}, whole-volume MB/s):", gb, memberCount);
        Console.WriteLine("  Target   Actual             LCN   WRITE qd1  WRITE c-qd8   READ qd1  READ qd8  Result");
        foreach (string line in summary) Console.WriteLine(line);
        if (keep) Console.WriteLine("Test file kept: " + sweepFile);
        else { File.Delete(sweepFile); Console.WriteLine("Test file deleted."); }
        return worst;
    }

    static int Main(string[] args)
    {
        foreach (string a in args)
        {
            if (a == "--help" || a == "-h") { Usage(); return 0; }
            if (a == "--version" || a == "-v") { Console.WriteLine("outerbench " + VersionTag); return 0; }
        }

        Options opt;
        string error;
        if (!ParseOptions(args, out opt, out error))
        {
            Console.WriteLine("error: " + error);
            Usage();
            return 2;
        }

        string logPath;
        StreamWriter log = OpenResultLog(opt, out logPath);
        TextWriter origOut = Console.Out;
        TeeWriter tee = null;
        if (log != null)
        {
            tee = new TeeWriter(origOut, log);
            Console.SetOut(tee);
        }
        int rc = 2;
        try
        {
            Console.WriteLine("Started: {0:yyyy-MM-dd HH:mm:ss}", DateTime.Now);
            Console.WriteLine("Version: {0}", VersionTag);
            Console.WriteLine("Command: {0}", Environment.CommandLine);
            rc = Run(opt);
        }
        catch (Exception e)
        {
            Console.WriteLine("unexpected error: " + e.Message);
            rc = 2;
        }
        finally
        {
            Console.WriteLine("Finished: {0:yyyy-MM-dd HH:mm:ss}  exit={1}", DateTime.Now, rc);
            Console.SetOut(origOut);
            if (tee != null) tee.Flush();
            if (log != null) log.Close();
        }
        return rc;
    }

    static int Run(Options opt)
    {
        string drive = opt.Drive;
        double gb = opt.Gb;
        double maxPct = opt.MaxPct;
        int runCount = opt.RunCount;
        int memberCount = opt.MemberCount;
        bool keep = opt.Keep;
        bool scanOnly = opt.ScanOnly;
        bool sweep = opt.Sweep;
        double stepPct = opt.StepPct;
        long forceLcn = opt.ForceLcn;
        string thresholdPath = opt.ThresholdPath;

        ThresholdRow[] thresholds;
        string defaultThresholds = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "outerbench_thresholds.csv");
        if (thresholdPath != null)
        {
            string err;
            thresholds = LoadThresholds(thresholdPath, out err);
            if (thresholds == null)
            {
                Console.WriteLine("cannot load thresholds {0}: {1}", thresholdPath, err);
                return 2;
            }
        }
        else if (File.Exists(defaultThresholds))
        {
            string err;
            thresholds = LoadThresholds(defaultThresholds, out err);
            if (thresholds == null)
            {
                Console.WriteLine("warning: ignoring {0}: {1}; using embedded thresholds", defaultThresholds, err);
                thresholds = DefaultThresholds();
            }
        }
        else
        {
            thresholds = DefaultThresholds();
        }
        string vol = @"\\.\" + drive;
        string root = drive + @"\";

        uint spc, bps, fc, tc;
        ulong freeAvail, totalBytesVol, totalFree;
        if (!GetDiskFreeSpaceW(root, out spc, out bps, out fc, out tc) ||
            !GetDiskFreeSpaceExW(root, out freeAvail, out totalBytesVol, out totalFree))
        {
            Console.WriteLine("cannot query volume: " + Marshal.GetLastWin32Error());
            return 2;
        }
        long clusterSize = (long)spc * bps;
        long totalClusters = (long)(totalBytesVol / (ulong)clusterSize);
        long minClusters = (long)Math.Ceiling(gb * 1024.0 * 1024.0 * 1024.0 / clusterSize);

        Console.WriteLine("Volume {0}  cluster={1:N0} B  total={2:N2} TB  free={3:N2} TB",
            drive, clusterSize, totalBytesVol / 1e12, totalFree / 1e12);
        Console.WriteLine("Requested {0} GB = {1:N0} clusters (outer limit: first {2:F0}% of volume)",
            gb, minClusters, maxPct);
        Console.WriteLine();

        SafeFileHandle vh;
        try { vh = Open(vol, GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING, 0); }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            Console.WriteLine("Run this tool as administrator.");
            return 2;
        }

        long maxLcn = (long)(totalClusters * (maxPct / 100.0));
        long runLcn, runLen;
        List<long[]> runs;

        if (sweep)
        {
            int rc = RunSweep(vh, root, totalClusters, clusterSize, minClusters, gb, runCount,
                memberCount, stepPct, thresholds, keep);
            vh.Close();
            return rc;
        }

        ScanBitmap(vh, totalClusters, clusterSize, minClusters, maxLcn, 12,
            !scanOnly, true, Math.Max(1, (1L << 30) / clusterSize), false,
            out runLcn, out runLen, out runs);

        if (runs.Count > 0)
        {
            Console.WriteLine("Largest free runs found (up to 12):");
            for (int i = 0; i < runs.Count; i++)
                Console.WriteLine("  LCN 0x{0:X10}  {1,9:N1} GB  at {2,6:F2}% of volume",
                    runs[i][0], runs[i][1] * (double)clusterSize / 1073741824.0,
                    runs[i][0] * 100.0 / totalClusters);
            Console.WriteLine();
        }

        if (scanOnly)
        {
            if (runLcn >= 0)
                Console.WriteLine("First free run >= {0} GB within {1:F0}%: LCN 0x{2:X} ({3:N1} GB)",
                    gb, maxPct, runLcn, runLen * (double)clusterSize / 1073741824.0);
            else
                Console.WriteLine("No free run >= {0} GB within the first {1:F0}% of the volume.", gb, maxPct);
            vh.Close();
            return 0;
        }

        long targetLcn;
        if (forceLcn >= 0) targetLcn = forceLcn;
        else if (runLcn >= 0) targetLcn = runLcn;
        else
        {
            Console.WriteLine("No free run of {0} GB found within the first {1:F0}% of the volume.", gb, maxPct);
            Console.WriteLine("Free space around the outer area, or raise --max-lcn (e.g. --max-lcn 100).");
            vh.Close();
            return 2;
        }

        string file = root + "__outerbench_tmp.bin";
        if (File.Exists(file)) File.Delete(file);
        long size = minClusters * clusterSize;
        CreateSized(file, size);

        SafeFileHandle fh = Open(file, GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING, 0);
        List<Extent> exts = GetExtents(fh, clusterSize);
        int before = exts.Count;
        MoveExtents(vh, fh, exts, targetLcn);
        exts = GetExtents(fh, clusterSize);
        fh.Close();

        bool contiguous = exts.Count > 0;
        long expect = exts.Count > 0 ? exts[0].Lcn : 0;
        for (int i = 0; i < exts.Count; i++)
        {
            if (exts[i].Lcn != expect) { contiguous = false; break; }
            expect = exts[i].Lcn + exts[i].Len;
        }
        long startLcn = exts.Count > 0 ? exts[0].Lcn : -1;
        double placementPct = startLcn >= 0 ? startLcn * 100.0 / totalClusters : -1;
        bool atTarget = exts.Count > 0 && exts[0].Lcn == targetLcn;

        Console.WriteLine("Test file: {0}  {1:N0} MB", file, size / 1048576);
        Console.WriteLine("Placement: LCN 0x{0:X}  ({1:F2}% of volume)  extents {2} -> {3}  physically contiguous: {4}",
            startLcn, placementPct, before, exts.Count, contiguous);
        if (!atTarget)
            Console.WriteLine("  note: file was not moved to target LCN 0x{0:X}; using actual placement.", targetLcn);
        if (!contiguous)
            Console.WriteLine("WARNING: file is not contiguous; qualification will be INCONCLUSIVE.");
        Console.WriteLine();

        double writeQd1, writeContigQd8, readQd1, readQd8;
        RunAllMeasurements(file, size, runCount, out writeQd1, out writeContigQd8, out readQd1, out readQd8);

        int verdict = Qualify(thresholds, placementPct, contiguous, memberCount, writeQd1, writeContigQd8, readQd1, readQd8);
        vh.Close();
        if (keep) Console.WriteLine("Test file kept: " + file);
        else { File.Delete(file); Console.WriteLine("Test file deleted."); }
        return verdict;
    }
}
