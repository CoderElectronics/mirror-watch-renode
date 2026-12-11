//
// Nordic nPM1100 PMIC as wired on the watch:
//   P0.02 CHG   open drain, low while charging
//   P0.03 ERR   open drain, low on fault
//   P0.30 SHPACT  MCU -> PMIC: high for >= 200 ms enters ship mode (battery disconnected)
//   P0.31 MODE    MCU -> PMIC: forced PWM when high (only tracked, no electrical effect)
// VBUS comes from the simulated USB cable. In ship mode the MCU is unpowered; only inserting USB
// brings the system back (a full power-on reset), as on the real board.
//
using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Npm1100 : IGPIOReceiver, INumberedGPIOOutput, IGPIOSender
    {
        public Npm1100(IMachine machine, Battery battery, NrfClockPower power)
        {
            this.machine = machine;
            this.battery = battery;
            this.power = power;
            chg = new GPIO();
            err = new GPIO();
            Connections = new Dictionary<int, IGPIO> { { 0, chg }, { 1, err } };
            power.VbusChanged += OnVbus;
            machine.ScheduleAction(TimeInterval.FromMilliseconds(50), _ => Poll());
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public bool ShipMode => ship;
        public bool ForcedPwm { get; private set; }
        public bool ShipRequested { get; private set; }

        public void Reset()
        {
            ShipRequested = false;
            shpact = false;
            mode = false;
            machine.ScheduleAction(TimeInterval.FromMicroseconds(10), _ => Drive());
        }

        // pins from the MCU: input 0 = SHPACT, input 1 = MODE
        public void OnGPIO(int number, bool value)
        {
            if(number == 0)
            {
                if(value && !shpact)
                {
                    shpactSince = machine.LocalTimeSource.ElapsedVirtualTime.TotalSeconds;
                    var gen = ++shipGen;
                    machine.ScheduleAction(TimeInterval.FromMilliseconds(200), _ => CheckShip(gen));
                }
                else if(!value)
                {
                    shipGen++;
                }
                shpact = value;
            }
            else if(number == 1)
            {
                mode = value;
                ForcedPwm = value;
            }
        }

        private void CheckShip(int gen)
        {
            if(gen != shipGen || !shpact)
            {
                return;
            }
            if(power.Vbus)
            {
                this.Log(LogLevel.Info, "SHPACT held but VBUS is present: ship mode not entered");
                return;
            }
            this.Log(LogLevel.Warning, "entering ship mode: system powered off, plug USB to wake");
            ship = true;
            ShipRequested = true;
            battery.LoadMa = 0.0014;
            foreach(var cpu in machine.SystemBus.GetCPUs())
            {
                cpu.IsHalted = true;
            }
        }

        private void OnVbus(bool present)
        {
            battery.UsbPowered = present;
            if(present && ship)
            {
                this.Log(LogLevel.Info, "USB inserted: leaving ship mode");
                ship = false;
                battery.LoadMa = 0.6;
                machine.RequestReset();
            }
            Drive();
        }

        private void Poll()
        {
            Drive();
            machine.ScheduleAction(TimeInterval.FromMilliseconds(100), _ => Poll());
        }

        private void Drive()
        {
            // open drain + internal pull-up: low when asserted, high otherwise
            chg.Set(!battery.Charging);
            err.Set(!battery.ForceFault);
        }

        private readonly IMachine machine;
        private readonly Battery battery;
        private readonly NrfClockPower power;
        private readonly GPIO chg, err;
        private bool shpact, mode, ship;
        private double shpactSince;
        private int shipGen;
    }
}
