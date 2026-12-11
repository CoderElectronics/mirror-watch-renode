//
// Sharp LS013B7DH03 128x128 reflective memory LCD.
//   SCS    P0.28 (active high chip select)      -> input 0
//   EXTCOMIN P0.27 (VCOM inversion, hardware)    -> input 1
//   DISP   P0.06 (display on/off)                -> input 2
//   EXTMODE P0.26 (high: EXTCOMIN drives VCOM)   -> input 3
// SPI protocol (3-wire, bits sent LSB first, so the raw SPIM bytes are used as-is):
//   [M0 M1 M2 ...] mode byte, then for M0=1 repeated [line(1..128), 16 data bytes, dummy byte],
//   M2=1 is "clear all". Pixel x of a line is bit (x & 7) of data byte (x >> 3), 1 = white.
// Besides the pixels this models the thing that damages the real panel: VCOM must keep alternating.
//
using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Text;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class SharpLcd : ISPIPeripheral, IGPIOReceiver
    {
        public const int Width = 128, Height = 128, Stride = 16;

        public SharpLcd(IMachine machine)
        {
            this.machine = machine;
            fb = new byte[Stride * Height];
            Clear(true);
            // supervise VCOM once per virtual second
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => Supervise());
        }

        // ---- state for UI/tests ----
        public bool DispOn { get; private set; }
        public bool HardwareVcom { get; private set; }
        public long FrameCount { get; private set; }      // number of completed SPI write transactions
        public long ClearCount { get; private set; }
        public long LinesWritten { get; private set; }
        public double VcomHz { get; private set; }
        public bool VcomOk { get; private set; } = true;
        public int VcomFaults { get; private set; }
        public bool Visible => DispOn;
        public double LastUpdateSeconds { get; private set; }
        public long Sequence { get { lock(seqLock) { return seq; } } }

        // Blocks until the framebuffer changed after `since` (or the timeout), returns the sequence.
        public long WaitForFrame(long since, int timeoutMs)
        {
            lock(seqLock)
            {
                if(seq == since)
                {
                    Monitor.Wait(seqLock, timeoutMs);
                }
                return seq;
            }
        }

        private void Bump()
        {
            lock(seqLock)
            {
                seq++;
                Monitor.PulseAll(seqLock);
            }
        }
        public byte[] Framebuffer { get { lock(fb) { return (byte[])fb.Clone(); } } }

        public void Reset()
        {
            csAsserted = false;
            state = State.Idle;
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case 0:
                if(value && !csAsserted)
                {
                    csAsserted = true;
                    state = State.Mode;
                }
                else if(!value && csAsserted)
                {
                    csAsserted = false;
                    if(wroteLines > 0)
                    {
                        FrameCount++;
                        LastUpdateSeconds = Now;
                        Bump();
                    }
                    wroteLines = 0;
                    state = State.Idle;
                }
                break;
            case 1:
                OnExtcom(value);
                break;
            case 2:
                if(DispOn != value)
                {
                    DispOn = value;
                    this.Log(LogLevel.Info, "DISP {0}", value ? "on" : "off");
                    lastEdge = Now;
                }
                break;
            case 3:
                HardwareVcom = value;
                break;
            }
        }

        public void FinishTransmission() { }

        public byte Transmit(byte b)
        {
            if(!csAsserted)
            {
                return 0;
            }
            switch(state)
            {
            case State.Mode:
                if((b & 0x02) != 0)
                {
                    OnVcomSoftware();
                }
                if((b & 0x04) != 0)
                {
                    Clear(true);
                    ClearCount++;
                    LastUpdateSeconds = Now;
                    Bump();
                    state = State.Idle;
                }
                else if((b & 0x01) != 0)
                {
                    state = State.Line;
                }
                else
                {
                    state = State.Idle; // pure VCOM / no-op command
                }
                break;
            case State.Line:
                line = b;
                col = 0;
                state = State.Data;
                break;
            case State.Data:
                if(line >= 1 && line <= Height)
                {
                    lock(fb)
                    {
                        fb[(line - 1) * Stride + col] = b;
                    }
                }
                col++;
                if(col == Stride)
                {
                    state = State.Dummy;
                    if(line >= 1 && line <= Height)
                    {
                        LinesWritten++;
                        wroteLines++;
                    }
                }
                break;
            case State.Dummy:
                state = State.Line; // next line address (a trailing dummy byte follows the last line)
                break;
            }
            return 0;
        }

        // ---- VCOM tracking ----
        private void OnExtcom(bool level)
        {
            if(level == extcomLevel)
            {
                return;
            }
            extcomLevel = level;
            Edge();
        }

        private void OnVcomSoftware()
        {
            Edge();
        }

        private void Edge()
        {
            var t = Now;
            if(lastEdge > 0 && t > lastEdge)
            {
                // a full VCOM period is two edges
                var hz = 0.5 / (t - lastEdge);
                VcomHz = VcomHz == 0 ? hz : VcomHz * 0.8 + hz * 0.2;
            }
            lastEdge = t;
            if(!VcomOk)
            {
                this.Log(LogLevel.Info, "VCOM alternating again");
                VcomOk = true;
            }
        }

        private void Supervise()
        {
            var t = Now;
            if(DispOn && t - lastEdge > 2.0)
            {
                if(VcomOk)
                {
                    VcomFaults++;
                    VcomOk = false;
                    VcomHz = 0;
                    this.Log(LogLevel.Warning, "VCOM has not toggled for {0:F1}s while DISP is on: DC bias would damage the panel", t - lastEdge);
                }
            }
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => Supervise());
        }

        // ---- helpers for tests / UI ----
        public int GetPixel(int x, int y)
        {
            if(x < 0 || y < 0 || x >= Width || y >= Height)
            {
                return -1;
            }
            lock(fb)
            {
                return (fb[y * Stride + (x >> 3)] >> (x & 7)) & 1;
            }
        }

        public int BlackPixels
        {
            get
            {
                var n = 0;
                lock(fb)
                {
                    foreach(var v in fb)
                    {
                        for(var i = 0; i < 8; i++) { if(((v >> i) & 1) == 0) { n++; } }
                    }
                }
                return n;
            }
        }

        public string Checksum
        {
            get
            {
                uint h = 2166136261;
                lock(fb) { foreach(var v in fb) { h = (h ^ v) * 16777619; } }
                return h.ToString("x8");
            }
        }

        // number of black pixels inside a rectangle
        public int BlackIn(int x, int y, int w, int h)
        {
            var n = 0;
            for(var j = y; j < y + h; j++) { for(var i = x; i < x + w; i++) { if(GetPixel(i, j) == 0) { n++; } } }
            return n;
        }

        public string Ascii()
        {
            var sb = new StringBuilder();
            for(var y = 0; y < Height; y += 2)
            {
                for(var x = 0; x < Width; x++)
                {
                    var a = GetPixel(x, y) == 0; var b = GetPixel(x, y + 1) == 0;
                    sb.Append(a && b ? '#' : (a ? '\u2580' : (b ? '\u2584' : ' ')));
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        public void SavePng(string path, int scale = 4)
        {
            File.WriteAllBytes(path, Png(scale));
            this.Log(LogLevel.Info, "saved {0}", path);
        }

        public byte[] Png(int scale = 1)
        {
            scale = Math.Max(1, scale);
            var w = Width * scale; var h = Height * scale;
            var raw = new byte[(w + 1) * h];
            var snapshot = Framebuffer;
            for(var y = 0; y < h; y++)
            {
                raw[y * (w + 1)] = 0;
                for(var x = 0; x < w; x++)
                {
                    var sx = x / scale; var sy = y / scale;
                    var white = ((snapshot[sy * Stride + (sx >> 3)] >> (sx & 7)) & 1) == 1;
                    raw[y * (w + 1) + 1 + x] = white ? (byte)0xFF : (byte)0x00;
                }
            }
            byte[] z;
            using(var ms = new MemoryStream())
            {
                using(var zs = new ZLibStream(ms, CompressionLevel.Fastest, true)) { zs.Write(raw, 0, raw.Length); }
                z = ms.ToArray();
            }
            using(var o = new MemoryStream())
            {
                o.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var ihdr = new byte[13];
                Be(ihdr, 0, (uint)w); Be(ihdr, 4, (uint)h); ihdr[8] = 8; ihdr[9] = 0;
                Chunk(o, "IHDR", ihdr); Chunk(o, "IDAT", z); Chunk(o, "IEND", new byte[0]);
                return o.ToArray();
            }
        }

        private static void Be(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4]; Be(len, 0, (uint)data.Length); s.Write(len, 0, 4);
            var td = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(type).CopyTo(td, 0); data.CopyTo(td, 4);
            s.Write(td, 0, td.Length);
            var crc = new byte[4]; Be(crc, 0, Crc(td)); s.Write(crc, 0, 4);
        }

        private static uint Crc(byte[] d)
        {
            var c = 0xFFFFFFFFu;
            foreach(var b in d)
            {
                c ^= b;
                for(var k = 0; k < 8; k++) { c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1; }
            }
            return ~c;
        }

        private void Clear(bool white)
        {
            lock(fb) { for(var i = 0; i < fb.Length; i++) { fb[i] = white ? (byte)0xFF : (byte)0; } }
        }

        private double Now => machine.LocalTimeSource.ElapsedVirtualTime.TotalSeconds;

        private enum State { Idle, Mode, Line, Data, Dummy }
        private readonly IMachine machine;
        private readonly object seqLock = new object();
        private long seq;
        private readonly byte[] fb;
        private State state;
        private bool csAsserted, extcomLevel;
        private int line, col, wroteLines;
        private double lastEdge;
    }
}
