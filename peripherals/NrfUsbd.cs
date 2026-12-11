//
// nRF52833 USBD, register level only: enough for Zephyr's usb_dc_nrfx / nrf_usbd_common stack to
// bring the device up (ENABLE -> EVENTCAUSE.READY, USBPULLUP, events and W1C status registers).
// There is no USB host behind it, so CDC-ACM / mcumgr traffic over USB is not simulated.
//
using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class NrfUsbd : IDoubleWordPeripheral, IKnownSize
    {
        public NrfUsbd(IMachine machine)
        {
            IRQ = new GPIO();
        }

        public long Size => 0x1000;
        public GPIO IRQ { get; }
        public bool PullUp => pullup;

        public void Reset()
        {
            regs.Clear();
            eventcause = 0;
            enabled = false;
            pullup = false;
            inten = 0;
            IRQ.Set(false);
        }

        public uint ReadDoubleWord(long offset)
        {
            var o = (uint)offset;
            switch(o)
            {
            case 0x400: return eventcause;
            case 0x500: return enabled ? 1u : 0u;
            case 0x504: return pullup ? 1u : 0u;
            case 0x300: case 0x304: case 0x308: return inten;
            default: return regs.TryGetValue(o, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var o = (uint)offset;
            switch(o)
            {
            case 0x400: eventcause &= ~value; return;           // write 1 to clear
            case 0x500:
                enabled = (value & 1) != 0;
                if(enabled)
                {
                    eventcause |= 1u << 11;                     // READY
                    this.Log(LogLevel.Debug, "USBD enabled");
                }
                return;
            case 0x504:
                pullup = (value & 1) != 0;
                this.Log(LogLevel.Info, "USB D+ pull-up {0}", pullup ? "on" : "off");
                return;
            case 0x304: inten |= value; return;
            case 0x308: inten &= ~value; return;
            case 0x468: case 0x46C: case 0x474:                 // EPSTATUS / EPDATASTATUS / USBADDR style W1C
                regs[o] = regs.TryGetValue(o, out var cur) ? cur & ~value : 0;
                return;
            default:
                regs[o] = value;
                return;
            }
        }

        private readonly Dictionary<uint, uint> regs = new Dictionary<uint, uint>();
        private uint eventcause, inten;
        private bool enabled, pullup;
    }
}
