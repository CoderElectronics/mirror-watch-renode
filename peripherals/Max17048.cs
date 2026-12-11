//
// Maxim MAX17048 fuel gauge (I2C 0x36). 16-bit big-endian registers, VCELL 78.125 uV/LSB,
// SOC in 1/256 %, CRATE 0.208 %/hr/LSB, VERSION 0x0010, CONFIG.SLEEP gated by MODE.EnSleep,
// reset through CMD 0x5400. Values come from the shared Battery model.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Max17048 : I2cRegDevice
    {
        public Max17048(IMachine machine, Battery battery) : base(machine)
        {
            this.battery = battery;
            DoReset();
        }

        public override void Reset() { }
        public bool Asleep => asleep;

        protected override byte ReadReg(byte reg)
        {
            var word = (byte)(reg & 0xFE);
            ushort v;
            switch(word)
            {
            case 0x02: v = (ushort)Math.Round(Sample().mv * 1000.0 / 78.125); break;
            case 0x04: v = (ushort)Math.Min(0xFFFF, Math.Round(Sample().soc * 256.0)); break;
            case 0x06: v = mode; break;
            case 0x08: v = 0x0012; break;                               // VERSION (0x001x)
            case 0x0A: v = hibrt; break;
            case 0x0C: v = config; break;
            case 0x14: v = valrt; break;
            case 0x16:
                var pctPerHr = battery.CurrentMa / battery.CapacityMah * 100.0;
                v = unchecked((ushort)(short)Math.Max(-32768, Math.Min(32767, Math.Round(pctPerHr / 0.208))));
                break;
            case 0x18: v = vreset; break;
            case 0x1A: v = status; break;
            default: v = 0; break;
            }
            return (reg & 1) == 0 ? (byte)(v >> 8) : (byte)(v & 0xFF);
        }

        protected override void WriteReg(byte reg, byte value)
        {
            var word = (byte)(reg & 0xFE);
            if(word == 0xFE && (reg & 1) == 0)
            {
                cmdHi = value;
                return;
            }
            if(word == 0xFE)
            {
                if(((cmdHi << 8) | value) == 0x5400)
                {
                    DoReset();
                }
                return;
            }
            // 16 bit registers are written MSB then LSB
            if((reg & 1) == 0)
            {
                pendingHi = value;
                return;
            }
            var w = (ushort)((pendingHi << 8) | value);
            switch(word)
            {
            case 0x06:
                mode = (ushort)(w & 0x2000);
                break;
            case 0x0C:
                var wasAsleep = asleep;
                config = w;
                if((mode & 0x2000) != 0)
                {
                    asleep = (w & 0x80) != 0;
                }
                else
                {
                    config = (ushort)(config & ~0x80);
                }
                if(asleep != wasAsleep)
                {
                    this.Log(LogLevel.Info, "gauge {0}", asleep ? "sleep" : "wake");
                    battery.GaugeAsleep = asleep;
                    if(asleep) { frozen = (battery.VoltageMv, battery.Soc); }
                }
                break;
            case 0x0A: hibrt = w; break;
            case 0x14: valrt = w; break;
            case 0x18: vreset = w; break;
            case 0x1A: status = w; break;
            }
        }

        private (double mv, double soc) Sample()
        {
            return asleep ? frozen : (battery.VoltageMv, battery.Soc);
        }

        private void DoReset()
        {
            mode = 0;
            config = 0x971C;
            hibrt = 0x3080;
            valrt = 0x00FF;
            vreset = 0x9696;
            status = 0x0100;     // RI: reset indicator
            asleep = false;
            battery.GaugeAsleep = false;
        }

        private readonly Battery battery;
        private ushort mode, config, hibrt, valrt, vreset, status;
        private byte pendingHi, cmdHi;
        private bool asleep;
        private (double, double) frozen;
    }
}
