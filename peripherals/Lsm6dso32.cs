//
// ST LSM6DSO32 6-axis IMU (I2C 0x6B). Models what the firmware uses:
//   * WHO_AM_I, software reset, memory bank select (user / sensor hub / embedded)
//   * accelerometer ODR / full-scale / power mode, gyro ODR (off by default, no gyro data)
//   * FIFO in bypass / FIFO / continuous modes with BDR batching, tagged 7-byte words
//     (tag + 6 data bytes), DIFF_FIFO level, wrap-around reads of FIFO_DATA_OUT_*
//   * synthetic acceleration (still / walk / run / manual) generated lazily from virtual time,
//     so sleeping the CPU costs nothing and the FIFO fills realistically.
//
using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Lsm6dso32 : I2cRegDevice
    {
        public Lsm6dso32(IMachine machine) : base(machine)
        {
            DoReset();
        }

        public override void Reset() { /* chip is not tied to the MCU reset */ }

        // ---- controls ----
        // still | walk | run | manual
        public string Profile
        {
            get => profile;
            set
            {
                switch(value)
                {
                case "still": case "walk": case "run": case "manual":
                    profile = value;
                    this.Log(LogLevel.Info, "motion profile: {0}", value);
                    break;
                default:
                    this.Log(LogLevel.Error, "unknown profile '{0}' (still, walk, run, manual)", value);
                    break;
                }
            }
        }

        public void SetAccel(double x, double y, double z)
        {
            manual[0] = x; manual[1] = y; manual[2] = z;
            profile = "manual";
        }

        public double Cadence { get; set; } = 0;   // steps/s override, 0 = profile default
        public int FifoLevel { get { Advance(); return fifo.Count; } }
        public bool AccelOn => XlOdrHz > 0;

        // ---- register file ----
        protected override void BeginAccess(bool write) { }

        protected override byte NextPointer(byte p)
        {
            if((regs[0x12] & 0x04) == 0)
            {
                return p; // IF_INC off
            }
            if(p == 0x7E)
            {
                return 0x78; // FIFO output wraps tag..z_h
            }
            return (byte)(p + 1);
        }

        protected override byte ReadReg(byte reg)
        {
            if(reg == 0x01)
            {
                return (byte)(bank << 6);
            }
            if(bank != 0)
            {
                return 0; // sensor hub / embedded function banks are not modelled (MASTER_CONFIG = 0)
            }
            Advance();
            switch(reg)
            {
            case 0x0F: return 0x6C;                                   // WHO_AM_I
            case 0x1E: return (byte)(XlOdrHz > 0 ? 0x01 : 0x00);        // STATUS_REG: XLDA
            case 0x20: case 0x21:                                      // OUT_TEMP
                var t = (short)((25.0 + 0.0) * 256 - 25 * 256 + 0); // 0 LSB = 25 degC
                return reg == 0x20 ? (byte)(t & 0xFF) : (byte)(t >> 8);
            case 0x28: case 0x29: case 0x2A: case 0x2B: case 0x2C: case 0x2D:
                return OutputByte(reg - 0x28);
            case 0x3A: return (byte)(fifo.Count & 0xFF);              // FIFO_STATUS1
            case 0x3B: return (byte)(((fifo.Count >> 8) & 3) | (overflow ? 0x40 : 0)); // FIFO_STATUS2
            case 0x78: case 0x79: case 0x7A: case 0x7B: case 0x7C: case 0x7D: case 0x7E:
                return FifoByte(reg - 0x78);
            default: return regs[reg];
            }
        }

        protected override void WriteReg(byte reg, byte value)
        {
            if(reg == 0x01)
            {
                bank = (value >> 6) & 3;
                return;
            }
            if(bank != 0)
            {
                return;
            }
            Advance();
            var old = regs[reg];
            switch(reg)
            {
            case 0x12: // CTRL3_C
                regs[reg] = (byte)(value & ~0x01);
                if((value & 1) != 0)
                {
                    DoReset();
                }
                break;
            case 0x0F: case 0x1E: case 0x3A: case 0x3B: // read only
                break;
            default:
                regs[reg] = value;
                break;
            }
            if(reg == 0x10 || reg == 0x09 || reg == 0x0A)
            {
                RestartSampling();
            }
            if(reg == 0x0A && (value & 7) != (old & 7))
            {
                if((value & 7) == 0)
                {
                    fifo.Clear(); // bypass empties the FIFO
                    overflow = false;
                }
            }
        }

        protected override void EndAccess()
        {
            // words fully read during this transaction leave the FIFO; a prefetched partial word stays
            var words = fifoServed / 7;
            for(var i = 0; i < words && fifo.Count > 0; i++)
            {
                fifo.Dequeue();
            }
            fifoServed = 0;
        }

        private byte FifoByte(int idx)
        {
            // Serve byte-by-byte; FIFO is popped when the transaction ends (see EndAccess).
            var wordIndex = fifoServed / 7;
            var inWord = fifoServed % 7;
            fifoServed++;
            if(wordIndex >= fifo.Count)
            {
                return 0;
            }
            var w = fifo.ToArray()[wordIndex];
            return w[inWord];
        }

        private void DoReset()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[0x12] = 0x04; // IF_INC
            fifo.Clear();
            overflow = false;
            bank = 0;
            fifoServed = 0;
            RestartSampling();
        }

        // ---- sampling ----
        private double XlOdrHz
        {
            get
            {
                switch((regs[0x10] >> 4) & 0xF)
                {
                case 1: return 12.5; case 2: return 26; case 3: return 52; case 4: return 104;
                case 5: return 208;  case 6: return 416; case 7: return 833; case 8: return 1666;
                case 9: return 3333; case 10: return 6666; case 11: return 1.6;
                default: return 0;
                }
            }
        }

        private double BdrXlHz
        {
            get
            {
                switch(regs[0x09] & 0xF)
                {
                case 1: return 12.5; case 2: return 26; case 3: return 52; case 4: return 104;
                case 5: return 208;  case 6: return 417; case 7: return 833; case 8: return 1667;
                case 9: return 3333; case 10: return 6667; case 11: return 1.6;
                default: return 0;
                }
            }
        }

        private double FullScaleG
        {
            get
            {
                switch((regs[0x10] >> 2) & 3)
                {
                case 0: return 4; case 1: return 32; case 2: return 8; default: return 16;
                }
            }
        }

        private void RestartSampling()
        {
            nextSample = NowSeconds + (BdrXlHz > 0 ? 1.0 / BdrXlHz : 0);
        }

        private bool FifoActive
        {
            get
            {
                var mode = regs[0x0A] & 7;
                return mode != 0 && BdrXlHz > 0 && XlOdrHz > 0;
            }
        }

        private void Advance()
        {
            if(!FifoActive)
            {
                nextSample = NowSeconds;
                return;
            }
            var rate = Math.Min(BdrXlHz, XlOdrHz);
            var dt = 1.0 / rate;
            var now = NowSeconds;
            if(nextSample > now)
            {
                return;
            }
            var n = (long)Math.Floor((now - nextSample) / dt) + 1;
            var first = n > Depth ? nextSample + (n - Depth) * dt : nextSample;
            var count = Math.Min(n, Depth);
            var mode = regs[0x0A] & 7;
            for(long i = 0; i < count; i++)
            {
                var t = first + i * dt;
                var raw = Sample(t);
                var w = new byte[7];
                w[0] = (byte)(2 << 3); // XL_NC tag
                for(var a = 0; a < 3; a++)
                {
                    w[1 + 2 * a] = (byte)(raw[a] & 0xFF);
                    w[2 + 2 * a] = (byte)((raw[a] >> 8) & 0xFF);
                }
                if(fifo.Count >= Depth)
                {
                    if(mode == 1) // FIFO mode stops when full
                    {
                        overflow = true;
                        break;
                    }
                    fifo.Dequeue();
                    overflow = true;
                }
                fifo.Enqueue(w);
            }
            nextSample += n * dt;
        }

        private byte OutputByte(int i)
        {
            var raw = Sample(NowSeconds);
            var v = raw[i / 2];
            return (i & 1) == 0 ? (byte)(v & 0xFF) : (byte)((v >> 8) & 0xFF);
        }

        private short[] Sample(double t)
        {
            var g = Acceleration(t);
            var lsbPerG = 32768.0 / FullScaleG;
            var r = new short[3];
            for(var a = 0; a < 3; a++)
            {
                var v = Math.Round(g[a] * lsbPerG);
                r[a] = (short)Math.Max(-32768, Math.Min(32767, v));
            }
            return r;
        }

        private double[] Acceleration(double t)
        {
            double f, amp;
            switch(profile)
            {
            case "walk": f = Cadence > 0 ? Cadence : 1.9; amp = 0.35; break;
            case "run":  f = Cadence > 0 ? Cadence : 2.8; amp = 1.1;  break;
            case "manual": return new[] { manual[0], manual[1], manual[2] };
            default:
                return new[] { Noise(t, 1), Noise(t, 2), 1.0 + Noise(t, 3) };
            }
            var w = 2 * Math.PI * f;
            return new[]
            {
                0.12 * amp * Math.Sin(w * t * 0.5) + Noise(t, 1),
                0.08 * amp * Math.Sin(w * t + 1.0) + Noise(t, 2),
                1.0 + amp * Math.Sin(w * t) + 0.35 * amp * Math.Sin(2 * w * t + 0.6) + Noise(t, 3),
            };
        }

        private static double Noise(double t, int axis)
        {
            // deterministic +-2 mg noise
            var k = (long)(t * 100000) * 2654435761L + axis * 40503L;
            return (((k >> 7) & 0xFF) - 128) / 128.0 * 0.002;
        }

        private const int Depth = 438; // 3 KB of FIFO, 7 bytes per tagged word
        private readonly byte[] regs = new byte[256];
        private readonly Queue<byte[]> fifo = new Queue<byte[]>();
        private readonly double[] manual = { 0, 0, 1 };
        private string profile = "still";
        private int bank, fifoServed;
        private bool overflow;
        private double nextSample;
    }
}
