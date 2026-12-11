//
// nRF52833 NVMC: page/chip/UICR erase on top of the plain flash memory region.
// The storage partition (config + internal littlefs) is mirrored to a host file so that
// settings survive both resets and simulator restarts.
//
using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class NrfNvmc : IDoubleWordPeripheral, IKnownSize
    {
        public NrfNvmc(IMachine machine, ulong flashBase = 0x0, ulong flashSize = 0x80000, ulong uicrBase = 0x10001000,
                       ulong uicrSize = 0x1000, ulong persistStart = 0x78000, ulong persistSize = 0x8000, string persistFile = "")
        {
            this.machine = machine;
            this.flashBase = flashBase;
            this.flashSize = flashSize;
            this.uicrBase = uicrBase;
            this.uicrSize = uicrSize;
            this.persistStart = persistStart;
            this.persistSize = persistSize;
            this.persistFile = SimPaths.Resolve(persistFile);
        }

        public void Reset()
        {
            config = 0;
        }

        public long Size => 0x1000;

        // Called from the platform script after the flash images were loaded.
        public void LoadPersisted()
        {
            if(string.IsNullOrEmpty(persistFile) || !File.Exists(persistFile))
            {
                return;
            }
            var data = File.ReadAllBytes(persistFile);
            if((ulong)data.Length != persistSize)
            {
                this.Log(LogLevel.Warning, "ignoring {0}: size {1} != {2}", persistFile, data.Length, persistSize);
                return;
            }
            machine.SystemBus.WriteBytes(data, flashBase + persistStart);
            snapshot = data;
            this.Log(LogLevel.Info, "restored internal storage from {0}", persistFile);
        }

        // Re-apply after a machine reset (Renode clears memory on reset).
        public void Restore()
        {
            if(snapshot != null)
            {
                machine.SystemBus.WriteBytes(snapshot, flashBase + persistStart);
            }
        }

        // Cheap in-memory copy on every flash operation, the host file write is debounced.
        private void TakeSnapshot()
        {
            snapshot = machine.SystemBus.ReadBytes(flashBase + persistStart, (int)persistSize);
            if(string.IsNullOrEmpty(persistFile) || saveScheduled)
            {
                return;
            }
            saveScheduled = true;
            machine.ScheduleAction(Antmicro.Renode.Time.TimeInterval.FromMilliseconds(250), _ =>
            {
                saveScheduled = false;
                Directory.CreateDirectory(Path.GetDirectoryName(persistFile));
                File.WriteAllBytes(persistFile, snapshot);
            });
        }

        public void Forget()
        {
            snapshot = null;
            if(!string.IsNullOrEmpty(persistFile) && File.Exists(persistFile))
            {
                File.Delete(persistFile);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch((uint)offset)
            {
            case 0x400: return 1; // READY
            case 0x408: return 1; // READYNEXT
            case 0x504: return config;
            case 0x540: return icachecnf;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch((uint)offset)
            {
            case 0x504:
                var wasWriting = config != 0;
                config = value & 3;
                if(wasWriting && config == 0)
                {
                    TakeSnapshot();
                }
                break;
            case 0x508: // ERASEPAGE
            case 0x510: // ERASEPCR0
                if(config != 2)
                {
                    this.Log(LogLevel.Warning, "ERASEPAGE 0x{0:X} ignored: CONFIG.WEN is not EEN", value);
                    break;
                }
                ErasePage(value);
                break;
            case 0x50C: // ERASEALL
                if(config == 2)
                {
                    Fill(flashBase, flashSize);
                    Fill(uicrBase, uicrSize);
                }
                break;
            case 0x514: // ERASEUICR
                if(config == 2)
                {
                    Fill(uicrBase, uicrSize);
                }
                break;
            case 0x540:
                icachecnf = value;
                break;
            }
        }

        private void ErasePage(uint addr)
        {
            var page = addr & ~0xFFFu;
            if(page >= flashSize)
            {
                this.Log(LogLevel.Warning, "erase of page 0x{0:X} outside flash", page);
                return;
            }
            Fill(flashBase + page, 0x1000);
        }

        private void Fill(ulong addr, ulong len)
        {
            var buf = new byte[len];
            for(var i = 0; i < buf.Length; i++)
            {
                buf[i] = 0xFF;
            }
            machine.SystemBus.WriteBytes(buf, addr);
        }

        private readonly IMachine machine;
        private readonly ulong flashBase, flashSize, uicrBase, uicrSize, persistStart, persistSize;
        private readonly string persistFile;
        private byte[] snapshot;
        private bool saveScheduled;
        private uint config, icachecnf;
    }
}
