//
// Base class for byte-register I2C slaves with a register pointer and auto-increment.
// The nRF TWI model hands over whole transactions: Write() gets [reg, data...] (or just [reg]
// to set the pointer), Read(n) is called byte by byte after a repeated start.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public abstract class I2cRegDevice : II2CPeripheral
    {
        protected I2cRegDevice(IMachine machine)
        {
            this.machine = machine;
        }

        public virtual void Reset()
        {
            // Chips on the watch are not wired to the MCU reset, so a CPU reset keeps their state.
            pointer = 0;
        }

        public void Write(byte[] data)
        {
            if(data.Length == 0)
            {
                return;
            }
            pointer = data[0];
            BeginAccess(true);
            for(var i = 1; i < data.Length; i++)
            {
                WriteReg(pointer, data[i]);
                pointer = NextPointer(pointer);
            }
            if(data.Length > 1)
            {
                EndWrite();
            }
        }

        public byte[] Read(int count = 1)
        {
            BeginAccess(false);
            var r = new byte[count];
            for(var i = 0; i < count; i++)
            {
                r[i] = ReadReg(pointer);
                pointer = NextPointer(pointer);
            }
            return r;
        }

        public virtual void FinishTransmission()
        {
            EndAccess();
        }

        protected abstract byte ReadReg(byte reg);
        protected abstract void WriteReg(byte reg, byte value);
        protected virtual byte NextPointer(byte p) { return (byte)(p + 1); }
        protected virtual void BeginAccess(bool write) { }
        protected virtual void EndWrite() { }
        protected virtual void EndAccess() { }

        protected TimeInterval Now => machine.LocalTimeSource.ElapsedVirtualTime;
        protected double NowSeconds => Now.TotalSeconds;

        protected byte pointer;
        protected readonly IMachine machine;
    }
}
