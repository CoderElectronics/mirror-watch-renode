//
// nRF52833 GPIO port: Renode's NRF52840_GPIO plus a working LATCH register.
//
// Renode models PIN_CNF.SENSE and the DETECT -> GPIOTE EVENTS_PORT path, but LATCH is only a tag
// that reads 0. On parts with LATCH (nRF52833/840), nrfx's PORT event handler reads LATCH to find
// the pins that fired and handles nothing else, so every SENSE-based interrupt (buttons, RV3028
// INT once the board DTS sets sense-edge-mask) reached the firmware as an empty PORT event.
//
// LATCH, per the product specification: bit n is set while pin n meets its PIN_CNF.SENSE
// condition, stays set until written with 1, and is set again right away if the pin still meets
// the condition when it is cleared. DETECTMODE is stored; LDETECT (DETECT taken from LATCH) is not
// modelled, DETECT always follows the pins directly as in the default mode.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode.Peripherals.Mirror
{
    // Re-implements IDoubleWordPeripheral so the bus calls the accessors below, not the base ones.
    public class NrfGpio : NRF52840_GPIO, IDoubleWordPeripheral
    {
        public NrfGpio(IMachine machine) : base(machine)
        {
            PinChanged += (_, __) => UpdateLatch();
        }

        public override void Reset()
        {
            base.Reset();
            latch = 0;
            detectMode = 0;
        }

        public new uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case LatchOffset:
                UpdateLatch();
                return latch;
            case DetectModeOffset:
                return detectMode;
            default:
                return base.ReadDoubleWord(offset);
            }
        }

        public new void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case LatchOffset:
                // write 1 to clear; pins still meeting their SENSE condition latch again at once
                latch &= ~value;
                UpdateLatch();
                return;
            case DetectModeOffset:
                detectMode = value & 1;
                if(detectMode != 0)
                {
                    this.Log(LogLevel.Warning, "DETECTMODE=LDETECT is not modelled, DETECT still follows the pins directly");
                }
                return;
            default:
                base.WriteDoubleWord(offset, value);
                // a PIN_CNF write can change SENSE (or the pin's input) and so start a match
                if(offset >= PinConfigureOffset && offset < PinConfigureOffset + 4 * Pins.Length)
                {
                    UpdateLatch();
                }
                return;
            }
        }

        // Latch every pin that currently meets its SENSE condition.
        private void UpdateLatch()
        {
            for(var i = 0; i < Pins.Length; i++)
            {
                if(Pins[i].IsSensing)
                {
                    latch |= 1u << i;
                }
            }
        }

        private uint latch;
        private uint detectMode;

        private const long LatchOffset = 0x20;
        private const long DetectModeOffset = 0x24;
        private const long PinConfigureOffset = 0x200;
    }
}
