//
// Bosch BMP581 barometer (I2C 0x47). Register-accurate for what the Zephyr driver and the app use:
// chip id, soft reset + POR status, NVM ready, OSR/ODR/power modes (standby, normal, forced,
// continuous, deep standby via DEEP_DIS) and the 24-bit temperature/pressure outputs.
// A forced conversion takes a realistic amount of time and the part returns to standby by itself.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Bmp581 : I2cRegDevice
    {
        public Bmp581(IMachine machine, double pressurePa = 101325.0, double temperatureC = 24.0) : base(machine)
        {
            Pressure = pressurePa;
            Temperature = temperatureC;
            DoReset();
        }

        public double Pressure { get; set; }      // Pa
        public double Temperature { get; set; }   // degC
        public int Conversions { get; private set; }

        // Altitude helper for tests: sets pressure from altitude over standard sea level.
        public void SetAltitude(double meters)
        {
            Pressure = 101325.0 * Math.Pow(1.0 - meters / 44330.0, 5.255);
        }

        protected override byte ReadReg(byte reg)
        {
            switch(reg)
            {
            case 0x01: return 0x50;                         // CHIP_ID
            case 0x02: return 0x02;                         // REV_ID
            case 0x11: return 0x01;                         // CHIP_STATUS: I2C mode
            case 0x1D: case 0x1E: case 0x1F:
            case 0x20: case 0x21: case 0x22:
                Update();
                return regs[reg];
            case 0x27:                                      // INT_STATUS, clears on read
                var v = intStatus;
                intStatus = 0;
                return v;
            case 0x28: return 0x02;                         // STATUS: NVM_RDY=1, NVM_ERR=0
            default: return regs[reg];
            }
        }

        protected override void WriteReg(byte reg, byte value)
        {
            switch(reg)
            {
            case 0x7E: // CMD
                if(value == 0xB6)
                {
                    DoReset();
                }
                return;
            case 0x37: // ODR_CONFIG: powermode[1:0], odr[6:2], deep_dis[7]
                var old = regs[reg];
                regs[reg] = value;
                var mode = value & 3;
                if(mode == 2)
                {
                    // forced: run one conversion, then back to standby
                    forcedUntil = NowSeconds + ConversionSeconds();
                    Conversions++;
                    Capture();
                    var gen = ++generation;
                    machine.ScheduleAction(TimeInterval.FromSeconds(ConversionSeconds()), _ => FinishForced(gen));
                }
                else if(mode == 1 || mode == 3)
                {
                    Capture();
                }
                break;
            default:
                regs[reg] = value;
                break;
            }
        }

        private double ConversionSeconds()
        {
            // 1x/1x oversampling ~2.1 ms, up to ~30 ms at 128x
            var osrP = (regs[0x36] >> 3) & 7;
            var osrT = regs[0x36] & 7;
            return 0.0021 + 0.0009 * (1 << Math.Max(osrP, osrT));
        }

        private void FinishForced(int gen)
        {
            if(gen != generation)
            {
                return;
            }
            // return to standby, keep the DEEP_DIS bit as written
            regs[0x37] = (byte)(regs[0x37] & ~3);
            Capture();
        }

        private void Update()
        {
            if((regs[0x37] & 3) == 1 || (regs[0x37] & 3) == 3)
            {
                Capture();
            }
        }

        private void Capture()
        {
            // temperature: 24-bit signed, 1/65536 degC. pressure: 24-bit, 1/64 Pa.
            var t = (int)Math.Round(Temperature * 65536.0);
            regs[0x1D] = (byte)(t & 0xFF);
            regs[0x1E] = (byte)((t >> 8) & 0xFF);
            regs[0x1F] = (byte)((t >> 16) & 0xFF);
            var p = (uint)Math.Round(Pressure * 64.0);
            regs[0x20] = (byte)(p & 0xFF);
            regs[0x21] = (byte)((p >> 8) & 0xFF);
            regs[0x22] = (byte)((p >> 16) & 0xFF);
        }

        private void DoReset()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[0x36] = 0x00;                // OSR: 1x, press disabled until configured
            regs[0x37] = 0x00 | 0x00;         // standby, deep standby enabled (DEEP_DIS = 0)
            intStatus = 0x10;                 // POR / soft-reset complete
            generation++;
            Capture();
        }

        private readonly byte[] regs = new byte[256];
        private byte intStatus;
        private double forcedUntil;
        private int generation;
    }
}
