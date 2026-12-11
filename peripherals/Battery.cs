//
// 150 mAh single-cell Li-ion/LiPo with the nPM1100 charger. Charge state is integrated in
// virtual time and can be accelerated so a full charge/discharge fits in a test.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Battery : IPeripheral
    {
        public Battery(IMachine machine, double socPercent = 80.0, double capacityMah = 150.0, double loadMa = 0.6)
        {
            this.machine = machine;
            Soc = socPercent;
            CapacityMah = capacityMah;
            LoadMa = loadMa;
            lastUpdate = 0;
        }

        public void Reset() { }

        public double CapacityMah { get; set; }
        public double LoadMa { get; set; }                 // average system load
        public double ChargeMa { get; set; } = 50.0;        // nPM1100 charge current while charging (CC phase)
        public double Acceleration { get; set; } = 1.0;     // virtual-time multiplier for charge dynamics
        public bool Connected { get; set; } = true;
        public bool UsbPowered { get; set; }
        public bool ForceFault { get; set; }
        public bool Frozen { get; set; }                   // do not integrate
        public bool GaugeAsleep { get; set; }              // MAX17048 sleep mode: stops tracking

        public double Soc
        {
            get { Update(); return soc; }
            set { Update(); soc = Math.Max(0, Math.Min(100, value)); }
        }

        public double VoltageMv => Connected ? Voltage(soc + 0 * Soc, Charging) : 0;
        public bool Charging => UsbPowered && Connected && !ForceFault && soc < 100.0;
        public bool Full => UsbPowered && Connected && soc >= 100.0;

        // net battery current in mA, positive = charging
        public double CurrentMa
        {
            get
            {
                if(!Connected) { return 0; }
                if(UsbPowered) { return Charging ? ChargeMa - LoadMa : 0; }
                return -LoadMa;
            }
        }

        public void Update()
        {
            var now = machine.LocalTimeSource.ElapsedVirtualTime.TotalSeconds;
            var dt = now - lastUpdate;
            lastUpdate = now;
            if(dt <= 0 || Frozen || !Connected || GaugeAsleep && false)
            {
                return;
            }
            var mah = CurrentMa * dt / 3600.0 * Acceleration;
            var prev = soc;
            soc = Math.Max(0, Math.Min(100, soc + mah / CapacityMah * 100.0));
            if(prev < 100.0 && soc >= 100.0)
            {
                this.Log(LogLevel.Info, "battery full");
            }
        }

        // Typical 4.2 V Li-ion discharge curve, piecewise linear.
        private static readonly double[] socPts = { 0, 5, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };
        private static readonly double[] mvPts = { 3300, 3500, 3600, 3680, 3730, 3770, 3810, 3870, 3950, 4040, 4120, 4200 };

        private static double Voltage(double s, bool charging)
        {
            s = Math.Max(0, Math.Min(100, s));
            var v = mvPts[mvPts.Length - 1];
            for(var i = 1; i < socPts.Length; i++)
            {
                if(s <= socPts[i])
                {
                    var f = (s - socPts[i - 1]) / (socPts[i] - socPts[i - 1]);
                    v = mvPts[i - 1] + f * (mvPts[i] - mvPts[i - 1]);
                    break;
                }
            }
            return charging ? Math.Min(4200, v + 60) : v;
        }

        private readonly IMachine machine;
        private double soc, lastUpdate;
    }
}
