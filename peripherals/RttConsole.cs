//
// SEGGER RTT up-channel 0 reader, exposed as a UART so that `showAnalyzer`,
// Robot's CreateTerminalTester and the logging all work on the firmware's console.
//
// The firmware (CONFIG_USE_SEGGER_RTT / CONFIG_RTT_CONSOLE) writes into a control block in RAM.
// The control block is located the same way a J-Link does: scan RAM for the "SEGGER RTT" ID.
//
using System;
using System.Text;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class RttConsole : IUART
    {
        public RttConsole(IMachine machine, ulong ramStart = 0x20000000, ulong ramSize = 0x20000, int pollMs = 5)
        {
            this.machine = machine;
            this.ramStart = ramStart;
            this.ramSize = ramSize;
            sysbus = machine.SystemBus;
            timer = new LimitTimer(machine.ClockSource, 1000, this, "rtt", limit: (ulong)pollMs,
                direction: Direction.Ascending, enabled: true, workMode: WorkMode.Periodic, eventEnabled: true);
            timer.LimitReached += Poll;
        }

        public void WriteChar(byte value) { /* down channel not supported */ }

        public string[] RecentLines(int n)
        {
            lock(history)
            {
                var skip = Math.Max(0, history.Count - n);
                return history.GetRange(skip, history.Count - skip).ToArray();
            }
        }

        public long LineCount { get { lock(history) { return total; } } }
        public void Reset() { controlBlock = 0; }

        public uint BaudRate => 115200;
        public Bits StopBits => Bits.One;
        public Parity ParityBit => Parity.None;
        public event Action<byte> CharReceived;

        private void Poll()
        {
            if(controlBlock == 0 && !Locate())
            {
                return;
            }
            var hdr = sysbus.ReadBytes(controlBlock + 16, 8);
            var nUp = BitConverter.ToUInt32(hdr, 0);
            if(nUp == 0 || nUp > 16)
            {
                controlBlock = 0; // not (or no longer) a valid block, e.g. after reset
                return;
            }
            var up = controlBlock + 24; // aUp[0]
            var d = sysbus.ReadBytes(up, 24);
            var buf = BitConverter.ToUInt32(d, 4);
            var size = BitConverter.ToUInt32(d, 8);
            var wr = BitConverter.ToUInt32(d, 12);
            var rd = BitConverter.ToUInt32(d, 16);
            if(size == 0 || wr >= size || rd >= size || rd == wr)
            {
                return;
            }
            var count = (int)(wr > rd ? wr - rd : size - rd + wr);
            var data = new byte[count];
            if(wr > rd)
            {
                Array.Copy(sysbus.ReadBytes(buf + rd, count), data, count);
            }
            else
            {
                var first = (int)(size - rd);
                Array.Copy(sysbus.ReadBytes(buf + rd, first), 0, data, 0, first);
                Array.Copy(sysbus.ReadBytes(buf, (int)wr), 0, data, first, (int)wr);
            }
            sysbus.WriteDoubleWord(up + 16, wr);
            var cb = CharReceived;
            foreach(var b in data)
            {
                cb?.Invoke(b);
                if(b == (byte)'\n')
                {
                    EmitLine();
                }
                else if(b != (byte)'\r' && b != 0x1b)
                {
                    line.Append((char)b);
                }
            }
        }

        private void EmitLine()
        {
            // strip ANSI colour codes left over from Zephyr's logger
            var s = System.Text.RegularExpressions.Regex.Replace(line.ToString(), "\\[[0-9;]*m", "");
            line.Clear();
            lock(history)
            {
                history.Add(s);
                total++;
                if(history.Count > 500)
                {
                    history.RemoveRange(0, 100);
                }
            }
            this.Log(LogLevel.Info, "{0}", s);
        }

        private bool Locate()
        {
            var ram = sysbus.ReadBytes(ramStart, (int)ramSize);
            var id = Encoding.ASCII.GetBytes("SEGGER RTT");
            for(var i = 0; i + 24 <= ram.Length; i += 4)
            {
                var ok = true;
                for(var j = 0; j < id.Length; j++)
                {
                    if(ram[i + j] != id[j]) { ok = false; break; }
                }
                if(ok)
                {
                    controlBlock = ramStart + (ulong)i;
                    this.Log(LogLevel.Debug, "RTT control block at 0x{0:X}", controlBlock);
                    return true;
                }
            }
            return false;
        }

        private readonly System.Collections.Generic.List<string> history = new System.Collections.Generic.List<string>();
        private long total;
        private ulong controlBlock;
        private readonly StringBuilder line = new StringBuilder();
        private readonly IMachine machine;
        private readonly IBusController sysbus;
        private readonly ulong ramStart, ramSize;
        private readonly LimitTimer timer;
    }
}
