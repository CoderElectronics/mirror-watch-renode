//
// Macronix MX25R6435F 8 MiB SPI NOR flash (SPIM1, CS = P0.13 active low).
// Real command set used by Zephyr's spi_nor driver: RDID, RDSR, WREN/WRDI, WRSR (+config regs),
// RDCR, READ/FAST_READ, PP, SE/BE32/BE64/CE, DPD/RDPD (deep power-down), RSTEN/RST.
// Flash semantics are kept: programming can only clear bits, erase sets them, WEL gates writes,
// WIP is held for the datasheet-typical busy time. Contents persist in a host file.
//
using System;
using System.Collections.Generic;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Mx25r6435f : ISPIPeripheral, IGPIOReceiver
    {
        // timeScale 0 makes erase/program instantaneous (fast tests), 1 = datasheet typical times.
        public Mx25r6435f(IMachine machine, string imageFile = "", double timeScale = 1.0)
        {
            this.machine = machine;
            this.timeScale = timeScale;
            mem = new byte[Size];
            for(var i = 0; i < mem.Length; i++)
            {
                mem[i] = 0xFF;
            }
            if(!string.IsNullOrEmpty(imageFile))
            {
                this.imageFile = SimPaths.Resolve(imageFile);
                if(File.Exists(this.imageFile))
                {
                    var d = File.ReadAllBytes(this.imageFile);
                    Array.Copy(d, mem, Math.Min(d.Length, mem.Length));
                    this.Log(LogLevel.Info, "loaded flash image {0} ({1} bytes)", this.imageFile, d.Length);
                }
            }
        }

        public const int Size = 8 * 1024 * 1024;

        public int EraseCount { get; private set; }
        public int ProgramCount { get; private set; }
        public bool DeepPowerDown => dpd;

        public void Reset()
        {
            // The part sits on the battery rail, a CPU reset does not reset it. Just drop any open transaction.
            state = State.Idle;
        }

        public void OnGPIO(int number, bool value)
        {
            var asserted = !value; // active low
            if(asserted && !csAsserted)
            {
                csAsserted = true;
                state = State.Cmd;
                n = 0;
            }
            else if(!asserted && csAsserted)
            {
                csAsserted = false;
                Complete();
                state = State.Idle;
            }
        }

        public void FinishTransmission() { }

        public void Save()
        {
            if(string.IsNullOrEmpty(imageFile))
            {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(imageFile));
            File.WriteAllBytes(imageFile, mem);
        }

        public void LoadImage(string file)
        {
            var d = File.ReadAllBytes(file);
            for(var i = 0; i < mem.Length; i++)
            {
                mem[i] = 0xFF;
            }
            Array.Copy(d, mem, Math.Min(d.Length, mem.Length));
            this.Log(LogLevel.Info, "flash image loaded from {0}", file);
            Save();
        }

        public void EraseChip()
        {
            for(var i = 0; i < mem.Length; i++)
            {
                mem[i] = 0xFF;
            }
            MarkDirty();
        }

        public byte Transmit(byte b)
        {
            if(!csAsserted)
            {
                return 0xFF;
            }
            if(dpd)
            {
                // only RDPD (0xAB) is accepted while in deep power-down
                if(state == State.Cmd)
                {
                    cmd = b;
                    state = cmd == 0xAB ? State.Res : State.Ignore;
                    n = 0;
                }
                else if(state == State.Res)
                {
                    n++;
                }
                return 0x00;
            }
            switch(state)
            {
            case State.Cmd:
                cmd = b;
                n = 0;
                return StartCommand();
            case State.Addr:
                addr = (addr << 8) | b;
                n++;
                if(n == 3)
                {
                    addr &= (uint)(Size - 1);
                    state = cmd == 0x0B ? State.Dummy : (cmd == 0x02 ? State.Program : (cmd == 0x03 ? State.Read : State.Idle));
                    if(cmd == 0x20 || cmd == 0x52 || cmd == 0xD8)
                    {
                        state = State.Idle;
                        DoErase(cmd, addr);
                    }
                    n = 0;
                }
                return 0xFF;
            case State.Dummy:
                state = State.Read;
                return 0xFF;
            case State.Read:
                var v = mem[addr];
                addr = (addr + 1) & (uint)(Size - 1);
                return v;
            case State.Program:
                if(wel && !wip)
                {
                    var page = addr & ~0xFFu;
                    mem[addr] &= b;
                    addr = page | ((addr + 1) & 0xFF); // wraps inside the 256 byte page
                    programmed = true;
                }
                return 0xFF;
            case State.Id:
                return n < idBytes.Length ? idBytes[n++] : (byte)0xFF;
            case State.Rdsr:
                return Status();
            case State.Rdcr:
                return n++ == 0 ? cr1 : cr2;
            case State.Wrsr:
                wrsr[Math.Min(n++, 2)] = b;
                wrsrLen = n;
                return 0xFF;
            case State.Res:
                n++;
                return n > 3 ? (byte)0x16 : (byte)0xFF; // electronic signature
            default:
                return 0xFF;
            }
        }

        private byte StartCommand()
        {
            switch(cmd)
            {
            case 0x9F: state = State.Id; return 0xFF;
            case 0x05: state = State.Rdsr; return 0xFF;
            case 0x15: state = State.Rdcr; return 0xFF;
            case 0x01: state = State.Wrsr; return 0xFF;
            case 0x06: if(!wip) { wel = true; } state = State.Idle; return 0xFF;
            case 0x04: wel = false; state = State.Idle; return 0xFF;
            case 0x03: case 0x0B: case 0x02: case 0x20: case 0x52: case 0xD8:
                addr = 0;
                state = State.Addr;
                return 0xFF;
            case 0x60: case 0xC7:
                state = State.Idle;
                DoErase(cmd, 0);
                return 0xFF;
            case 0xB9: state = State.Idle; dpdPending = true; return 0xFF;
            case 0xAB: state = State.Res; return 0xFF;
            case 0x66: rstEn = true; state = State.Idle; return 0xFF;
            case 0x99:
                if(rstEn) { wel = false; wip = false; dpd = false; }
                rstEn = false; state = State.Idle; return 0xFF;
            default:
                this.Log(LogLevel.Warning, "unsupported command 0x{0:X2}", cmd);
                state = State.Ignore;
                return 0xFF;
            }
        }

        // Commands that act on CS rising edge.
        private void Complete()
        {
            if(state == State.Program || (cmd == 0x02 && programmed))
            {
                if(programmed)
                {
                    ProgramCount++;
                    wel = false;
                    BusyFor(1.0 * 0.85);
                    MarkDirty();
                    programmed = false;
                }
            }
            else if(cmd == 0x01 && wrsrLen > 0 && wel)
            {
                sr = (byte)(wrsr[0] & 0xFC);
                if(wrsrLen > 1) { cr1 = wrsr[1]; }
                if(wrsrLen > 2) { cr2 = wrsr[2]; }
                wel = false;
                BusyFor(10);
            }
            if(dpdPending)
            {
                dpdPending = false;
                dpd = true;
            }
            else if(dpd && cmd == 0xAB)
            {
                dpd = false;
            }
            wrsrLen = 0;
            if(cmd != 0x02) { programmed = false; }
        }

        private void DoErase(byte c, uint a)
        {
            if(!wel || wip)
            {
                return;
            }
            int len; double ms;
            switch(c)
            {
            case 0x20: len = 4096; ms = 40; break;
            case 0x52: len = 32768; ms = 250; break;
            case 0xD8: len = 65536; ms = 350; break;
            default: len = Size; ms = 20000; break;
            }
            var start = (int)(a & ~(uint)(len - 1));
            for(var i = 0; i < len; i++)
            {
                mem[start + i] = 0xFF;
            }
            EraseCount++;
            wel = false;
            BusyFor(ms);
            MarkDirty();
        }

        private byte Status()
        {
            return (byte)(sr | (wip ? 1 : 0) | (wel ? 2 : 0));
        }

        private void BusyFor(double ms)
        {
            if(timeScale <= 0)
            {
                return;
            }
            wip = true;
            var gen = ++busyGen;
            machine.ScheduleAction(TimeInterval.FromMicroseconds((ulong)(ms * timeScale * 1000)), _ => { if(gen == busyGen) { wip = false; } });
        }

        private void MarkDirty()
        {
            if(imageFile == null || saveScheduled)
            {
                return;
            }
            saveScheduled = true;
            machine.ScheduleAction(TimeInterval.FromMilliseconds(250), _ => { saveScheduled = false; try { Save(); } catch(IOException e) { this.Log(LogLevel.Warning, "save failed: {0}", e.Message); } });
        }

        private enum State { Idle, Cmd, Addr, Dummy, Read, Program, Id, Rdsr, Rdcr, Wrsr, Res, Ignore }

        private static readonly byte[] idBytes = { 0xC2, 0x28, 0x17 };
        private readonly IMachine machine;
        private readonly double timeScale;
        private readonly byte[] mem;
        private readonly string imageFile;
        private readonly byte[] wrsr = new byte[3];
        private State state = State.Idle;
        private bool csAsserted, wel, wip, dpd, dpdPending, rstEn, programmed, saveScheduled;
        private byte cmd, sr, cr1, cr2;
        private uint addr;
        private int n, wrsrLen, busyGen;
    }
}
