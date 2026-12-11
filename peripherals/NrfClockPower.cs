//
// nRF52833 CLOCK + POWER (they share one register block at 0x40000000).
//
// Beyond what Renode's NRF_CLOCK stub does, this models what the watch firmware depends on:
//   * VBUS detect is controllable (USBREGSTATUS, USBDETECTED/USBREMOVED/USBPWRRDY events + IRQ),
//     driven by the nPM1100 model / UI "plug USB" button.
//   * SYSTEMOFF really stops the CPU. A GPIO SENSE match or VBUS insertion wakes it through a reset
//     with the proper RESETREAS bit, like the real chip.
//   * RESETREAS survives resets and is write-1-to-clear.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class NrfClockPower : IDoubleWordPeripheral, IKnownSize
    {
        public NrfClockPower(IMachine machine, NRF52840_GPIO gpio0 = null, NRF52840_GPIO gpio1 = null)
        {
            this.machine = machine;
            this.ports = new[] { gpio0, gpio1 };
            IRQ = new GPIO();
            foreach(var p in ports)
            {
                if(p != null)
                {
                    p.Detect += OnGpioDetect;
                }
            }
        }

        public void Reset()
        {
            hfclkStarted = lfclkStarted = false;
            evHfclk = evLfclk = evUsbDet = evUsbRem = evUsbRdy = evPofwarn = false;
            inten = 0;
            lfclkSrc = 0;
            systemOff = false;
            dcdcen = 0;
            // RESETREAS is not cleared by software resets; set the cause for this one.
            if(booted)
            {
                resetReas |= pendingReason != 0 ? pendingReason : ResetSreq;
            }
            pendingReason = 0;
            booted = true;
            UpdateIrq();
        }

        public long Size => 0x1000;
        public GPIO IRQ { get; }
        public bool Vbus => vbus;
        public bool PoweredOff => systemOff;
        public event Action<bool> VbusChanged;

        // ---- control surface (monitor / UI) ----
        public void SetVbus(bool present)
        {
            if(vbus == present)
            {
                return;
            }
            vbus = present;
            this.Log(LogLevel.Info, "VBUS {0}", present ? "attached" : "removed");
            if(present)
            {
                evUsbDet = true;
                evUsbRdy = true;
            }
            else
            {
                evUsbRem = true;
            }
            UpdateIrq();
            VbusChanged?.Invoke(present);
            if(present && systemOff)
            {
                Wake(ResetVbus);
            }
        }

        public void WakeFromOff(uint reason)
        {
            if(systemOff)
            {
                Wake(reason);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch((uint)offset)
            {
            case 0x100: return evHfclk ? 1u : 0u;
            case 0x104: return evLfclk ? 1u : 0u;
            case 0x108: return evPofwarn ? 1u : 0u;
            case 0x10C: return 0; // DONE (LFRC calibration), never raised
            case 0x110: return 0; // CTTO
            case 0x114: return 0; // SLEEPENTER
            case 0x118: return 0; // SLEEPEXIT
            case 0x11C: return evUsbDet ? 1u : 0u;
            case 0x120: return evUsbRem ? 1u : 0u;
            case 0x124: return evUsbRdy ? 1u : 0u;
            case 0x304: // INTENSET
            case 0x308: return inten;
            case 0x400: return resetReas;
            case 0x408: return hfclkStarted ? 1u : 0u;                                  // HFCLKRUN
            case 0x40C: return hfclkStarted ? ((1u << 16) | 1u) : 0u;                    // HFCLKSTAT
            case 0x414: return lfclkStarted ? 1u : 0u;                                  // LFCLKRUN
            case 0x418: return (lfclkStarted ? (1u << 16) : 0u) | lfclkSrc;              // LFCLKSTAT
            case 0x41C: return lfclkSrc;                                                // LFCLKSRCCOPY
            case 0x428: return 0xFFFFFFFF >> (32 - 16);                                  // RAMSTATUS
            case 0x438: return (vbus ? 1u : 0u) | (vbus ? 2u : 0u);                      // USBREGSTATUS
            case 0x500: return 0;
            case 0x510: return pofcon;
            case 0x51C: return gpregret;
            case 0x520: return gpregret2;
            case 0x518: return lfclkSrc;
            case 0x578: return dcdcen;
            case 0x580: return dcdcen0;
            case 0x640: return vbus ? 1u : 0u;                                          // MAINREGSTATUS
            default:
                this.Log(LogLevel.Noisy, "read 0x{0:X}", offset);
                return regs.TryGetValue((uint)offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch((uint)offset)
            {
            case 0x000: hfclkStarted = true; evHfclk = true; UpdateIrq(); break;
            case 0x004: hfclkStarted = false; evHfclk = false; UpdateIrq(); break;
            case 0x008: lfclkStarted = true; evLfclk = true; UpdateIrq(); break;
            case 0x00C: lfclkStarted = false; evLfclk = false; UpdateIrq(); break;
            case 0x100: evHfclk = value != 0; UpdateIrq(); break;
            case 0x104: evLfclk = value != 0; UpdateIrq(); break;
            case 0x108: evPofwarn = value != 0; UpdateIrq(); break;
            case 0x11C: evUsbDet = value != 0; UpdateIrq(); break;
            case 0x120: evUsbRem = value != 0; UpdateIrq(); break;
            case 0x124: evUsbRdy = value != 0; UpdateIrq(); break;
            case 0x304: inten |= value; UpdateIrq(); break;
            case 0x308: inten &= ~value; UpdateIrq(); break;
            case 0x400: resetReas &= ~value; break;
            case 0x500:
                if((value & 1) != 0)
                {
                    EnterSystemOff();
                }
                break;
            case 0x510: pofcon = value; break;
            case 0x518: lfclkSrc = value & 3; break;
            case 0x51C: gpregret = value & 0xFF; break;
            case 0x520: gpregret2 = value & 0xFF; break;
            case 0x578: dcdcen = value & 1; break;
            case 0x580: dcdcen0 = value & 1; break;
            default:
                regs[(uint)offset] = value; // TASKS_*, TRACECONFIG, HFXODEBOUNCE, CTIV, ...
                break;
            }
        }

        private void EnterSystemOff()
        {
            // Entering SYSTEMOFF with a SENSE condition already true wakes up right away.
            foreach(var p in ports)
            {
                if(p == null)
                {
                    continue;
                }
                foreach(var pin in p.Pins)
                {
                    if(pin.IsSensing)
                    {
                        this.Log(LogLevel.Info, "SYSTEMOFF: SENSE already asserted, waking immediately");
                        pendingReason = ResetOff;
                        machine.RequestReset();
                        return;
                    }
                }
            }
            this.Log(LogLevel.Info, "SYSTEMOFF entered (wakes on GPIO SENSE or VBUS)");
            systemOff = true;
            foreach(var cpu in machine.SystemBus.GetCPUs())
            {
                cpu.IsHalted = true;
            }
        }

        private void OnGpioDetect()
        {
            if(systemOff)
            {
                this.Log(LogLevel.Info, "SYSTEMOFF: woken by GPIO SENSE");
                Wake(ResetOff);
            }
        }

        private void Wake(uint reason)
        {
            systemOff = false;
            pendingReason = reason;
            machine.RequestReset();
        }

        private void UpdateIrq()
        {
            var irq = (evHfclk && (inten & 1) != 0) || (evLfclk && (inten & 2) != 0)
                || (evPofwarn && (inten & 4) != 0) || (evUsbDet && (inten & 0x80) != 0)
                || (evUsbRem && (inten & 0x100) != 0) || (evUsbRdy && (inten & 0x200) != 0);
            IRQ.Set(irq);
        }

        private const uint ResetSreq = 1u << 2;
        private const uint ResetOff = 1u << 16;
        private const uint ResetVbus = 1u << 20;

        private readonly IMachine machine;
        private readonly NRF52840_GPIO[] ports;
        private readonly System.Collections.Generic.Dictionary<uint, uint> regs = new System.Collections.Generic.Dictionary<uint, uint>();
        private bool hfclkStarted, lfclkStarted, evHfclk, evLfclk, evUsbDet, evUsbRem, evUsbRdy, evPofwarn;
        private bool vbus, systemOff, booted;
        private uint inten, lfclkSrc, resetReas, pendingReason, pofcon, gpregret, gpregret2, dcdcen, dcdcen0;
    }
}
