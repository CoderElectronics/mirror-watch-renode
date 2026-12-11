//
// Micro Crystal RV-3028-C7 RTC (I2C 0x52). Keeps real calendar time from the virtual clock.
// Models BCD time/date, alarm (minute/hour/date-or-weekday), the 1 s / 1 min update interrupt,
// status flags with INT (open-drain, active low) driven from the enabled flags, power-on reset flag,
// and the configuration EEPROM command interface that the Zephyr driver exercises on init.
//
using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Rv3028 : I2cRegDevice, IGPIOSender, INumberedGPIOOutput
    {
        // startTime: "host" starts from the PC's clock with a valid time (battery-backed RTC),
        //            "unset" starts like a fresh chip: 2000-01-01 and PORF set (firmware sees "no time").
        public Rv3028(IMachine machine, string startTime = "host") : base(machine)
        {
            var irq = new GPIO();
            Connections = new Dictionary<int, IGPIO> { { 0, irq } };
            INT = irq;
            eeprom = new byte[8];
            regs[0x28] = 0x40; // HID=4 VID=0
            if(startTime == "unset")
            {
                baseTime = new DateTime(2000, 1, 1, 0, 0, 0);
                regs[0x0E] |= 0x01; // PORF
            }
            else
            {
                baseTime = DateTime.Now;
                baseTime = new DateTime(baseTime.Year, baseTime.Month, baseTime.Day, baseTime.Hour, baseTime.Minute, baseTime.Second);
            }
            baseVirtual = 0;
            regs[0x0F] = 0x00;
            regs[0x37] = 0x00;
            regs[0x35] = 0x07;
            // alarm registers power up with AE = 0 (compare enabled, value 0)
            Schedule();
            // INT is idle high (open drain + pull-up)
            INT.Set(true);
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public GPIO INT { get; }

        public override void Reset()
        {
            // not wired to the MCU reset line; only re-assert the idle INT level
            UpdateInt();
        }

        public DateTime Now_ => Clock();

        public void SetTime(string iso)
        {
            var t = DateTime.Parse(iso);
            SetClock(t);
            regs[0x0E] &= unchecked((byte)~0x01);
            this.Log(LogLevel.Info, "RTC set to {0:s}", t);
        }

        public string TimeString => Clock().ToString("s");
        public bool PowerOnFlag => (regs[0x0E] & 1) != 0;

        // ---- time keeping ----
        private DateTime Clock()
        {
            var elapsed = NowSeconds - baseVirtual;
            return baseTime.AddSeconds(Math.Floor(elapsed));
        }

        private void SetClock(DateTime t)
        {
            baseTime = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second);
            baseVirtual = NowSeconds;
            Schedule();
        }

        private void Schedule()
        {
            var gen = ++generation;
            // next whole-second boundary of the RTC counter
            var frac = (NowSeconds - baseVirtual) % 1.0;
            var delay = 1.0 - frac;
            machine.ScheduleAction(TimeInterval.FromSeconds(delay), _ => Tick(gen));
        }

        private void Tick(int gen)
        {
            if(gen != generation)
            {
                return;
            }
            var t = Clock();
            if((regs[0x10] & 0x20) != 0 || true)
            {
                var minuteUpdate = (regs[0x0F] & 0x10) != 0;
                if(!minuteUpdate || t.Second == 0)
                {
                    regs[0x0E] |= 0x10; // UF
                }
            }
            if(t.Second == 0 && AlarmMatches(t))
            {
                regs[0x0E] |= 0x04; // AF
            }
            UpdateInt();
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => Tick(gen));
        }

        private bool AlarmMatches(DateTime t)
        {
            var aeM = (regs[0x07] & 0x80) != 0;
            var aeH = (regs[0x08] & 0x80) != 0;
            var aeD = (regs[0x09] & 0x80) != 0;
            if(!aeM && FromBcd(regs[0x07] & 0x7F) != t.Minute)
            {
                return false;
            }
            if(!aeH && FromBcd(regs[0x08] & 0x3F) != t.Hour)
            {
                return false;
            }
            if(!aeD)
            {
                var dateMode = (regs[0x0F] & 0x20) != 0;
                var v = FromBcd(regs[0x09] & 0x3F);
                if(dateMode ? v != t.Day : v != (int)t.DayOfWeek)
                {
                    return false;
                }
            }
            return true;
        }

        private void UpdateInt()
        {
            var c2 = regs[0x10];
            var st = regs[0x0E];
            var active = ((st & 0x04) != 0 && (c2 & 0x08) != 0)   // AF & AIE
                      || ((st & 0x10) != 0 && (c2 & 0x20) != 0)   // UF & UIE
                      || ((st & 0x08) != 0 && (c2 & 0x10) != 0)   // TF & TIE
                      || ((st & 0x02) != 0 && (c2 & 0x04) != 0);  // EVF & EIE
            INT.Set(!active);
        }

        // ---- registers ----
        protected override void BeginAccess(bool write)
        {
            if(write)
            {
                snapshot = null;
            }
        }

        protected override void EndAccess() { snapshot = null; }

        protected override byte ReadReg(byte reg)
        {
            if(reg <= 0x06 || (reg >= 0x1B && reg <= 0x1E))
            {
                var t = snapshot ?? (snapshot = Clock()).Value;
                switch(reg)
                {
                case 0x00: return ToBcd(t.Second);
                case 0x01: return ToBcd(t.Minute);
                case 0x02: return ToBcd(t.Hour);
                case 0x03: return (byte)t.DayOfWeek;
                case 0x04: return ToBcd(t.Day);
                case 0x05: return ToBcd(t.Month);
                case 0x06: return ToBcd(t.Year % 100);
                default:
                    var unix = (uint)(t.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                    return (byte)(unix >> (8 * (reg - 0x1B)));
                }
            }
            return regs[reg];
        }

        protected override void WriteReg(byte reg, byte value)
        {
            if(reg <= 0x06)
            {
                var t = Clock();
                int s = t.Second, mi = t.Minute, h = t.Hour, d = t.Day, mo = t.Month, y = t.Year;
                switch(reg)
                {
                case 0x00: s = FromBcd(value & 0x7F); break;
                case 0x01: mi = FromBcd(value & 0x7F); break;
                case 0x02: h = FromBcd(value & 0x3F); break;
                case 0x03: return; // weekday is derived from the date here
                case 0x04: d = FromBcd(value & 0x3F); break;
                case 0x05: mo = FromBcd(value & 0x1F); break;
                case 0x06: y = 2000 + FromBcd(value); break;
                }
                try
                {
                    d = Math.Min(d, DateTime.DaysInMonth(Math.Max(1, y), Math.Max(1, Math.Min(12, mo))));
                    SetClock(new DateTime(y, Math.Max(1, Math.Min(12, mo)), Math.Max(1, d), Math.Min(23, h), Math.Min(59, mi), Math.Min(59, s)));
                }
                catch(ArgumentOutOfRangeException)
                {
                    this.Log(LogLevel.Warning, "ignoring invalid RTC time write");
                }
                return;
            }
            switch(reg)
            {
            case 0x0E:
                // flags are cleared by writing 0, a written 1 keeps nothing new
                regs[0x0E] = (byte)(regs[0x0E] & (value | 0x80));
                UpdateInt();
                return;
            case 0x0F:
                regs[reg] = value;
                return;
            case 0x10:
                if((value & 0x01) != 0) // RESET
                {
                    value &= 0xFE;
                }
                regs[reg] = value;
                UpdateInt();
                return;
            case 0x27: // EEPROM command
                regs[reg] = value;
                EepromCommand(value);
                return;
            case 0x28: return;
            default:
                regs[reg] = value;
                return;
            }
        }

        private void EepromCommand(byte cmd)
        {
            switch(cmd)
            {
            case 0x11: // UPDATE: RAM -> EEPROM
                for(var i = 0; i < 8; i++) { eeprom[i] = regs[0x30 + i]; }
                break;
            case 0x12: // REFRESH: EEPROM -> RAM
                for(var i = 0; i < 8; i++) { regs[0x30 + i] = eeprom[i]; }
                break;
            case 0x21: // WRITE one EEPROM byte
                if(regs[0x25] >= 0x30 && regs[0x25] < 0x38) { eeprom[regs[0x25] - 0x30] = regs[0x26]; }
                break;
            case 0x22: // READ one EEPROM byte
                if(regs[0x25] >= 0x30 && regs[0x25] < 0x38) { regs[0x26] = eeprom[regs[0x25] - 0x30]; }
                break;
            default:
                return;
            }
            // EEBUSY for 1 ms (read/refresh) or 10 ms (write/update)
            regs[0x0E] |= 0x80;
            var ms = (cmd == 0x12 || cmd == 0x22) ? 1 : 10;
            machine.ScheduleAction(TimeInterval.FromMilliseconds(ms), _ => regs[0x0E] &= 0x7F);
        }

        private static byte ToBcd(int v) { return (byte)(((v / 10) << 4) | (v % 10)); }
        private static int FromBcd(int v) { return ((v >> 4) & 0xF) * 10 + (v & 0xF); }

        private readonly byte[] regs = new byte[256];
        private readonly byte[] eeprom;
        private DateTime baseTime;
        private double baseVirtual;
        private DateTime? snapshot;
        private int generation;
    }
}
