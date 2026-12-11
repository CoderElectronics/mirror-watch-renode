//
// TI DRV2605L haptic driver (I2C 0x5A). Models the register file, soft reset, the ROM waveform
// sequencer (GO bit, 8 slots, wait entries) and RTP mode. Playback is time-accurate: GO stays
// set while the sequence "plays" and then self-clears, like the real part.
//
using System;
using System.Collections.Generic;
using System.Text;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class Drv2605L : I2cRegDevice
    {
        public Drv2605L(IMachine machine, int effectMs = 80) : base(machine)
        {
            this.effectMs = effectMs;
            ResetRegs();
        }

        // ---- observable state (UI / tests) ----
        public bool Vibrating => playing || rtpAmplitude != 0;
        public int PlayCount { get; private set; }
        public string LastEffects { get; private set; } = "";
        public event Action<string> Played;
        public string Log_() { return string.Join(" | ", history); }
        public void ClearHistory() { history.Clear(); PlayCount = 0; LastEffects = ""; }

        protected override byte ReadReg(byte reg)
        {
            if(reg == 0x00)
            {
                return 0xE0; // DEVICE_ID = 7 (DRV2605L), DIAG_RESULT = 0
            }
            return regs[reg];
        }

        protected override void WriteReg(byte reg, byte value)
        {
            switch(reg)
            {
            case 0x01: // MODE
                if((value & 0x80) != 0)
                {
                    ResetRegs();
                    return;
                }
                regs[reg] = value;
                if(!Standby && Mode == 5 && rtpAmplitude != 0)
                {
                    Notify("rtp amp=" + rtpAmplitude);
                }
                break;
            case 0x02: // RTP input
                regs[reg] = value;
                rtpAmplitude = Mode == 5 && !Standby ? value : (byte)0;
                if(Mode == 5)
                {
                    Notify("rtp amp=" + value);
                }
                break;
            case 0x0C: // GO
                regs[reg] = (byte)(value & 1);
                if((value & 1) != 0)
                {
                    StartGo();
                }
                else
                {
                    StopPlayback();
                }
                break;
            default:
                regs[reg] = value;
                break;
            }
        }

        private bool Standby => (regs[0x01] & 0x40) != 0;
        private int Mode => regs[0x01] & 7;

        private void ResetRegs()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[0x01] = 0x40; // standby after reset
            regs[0x03] = 0x01;
            regs[0x04] = 0x01;
            regs[0x0D] = 0x00;
            regs[0x16] = 0x3E;
            regs[0x17] = 0x8C;
            regs[0x1A] = 0xB6;
            regs[0x1B] = 0x93;
            regs[0x1C] = 0xF5;
            regs[0x1D] = 0x80;
            regs[0x1E] = 0x20;
            playing = false;
            rtpAmplitude = 0;
            generation++;
        }

        private void StartGo()
        {
            if(Standby)
            {
                this.Log(LogLevel.Warning, "GO while in standby, ignored");
                regs[0x0C] = 0;
                return;
            }
            if(Mode != 0)
            {
                // diagnostics / auto-cal run for a fixed time; PWM/analog/RTP ignore GO
                if(Mode == 6 || Mode == 7)
                {
                    var g = ++generation;
                    playing = true;
                    machine.ScheduleAction(TimeInterval.FromMilliseconds(Mode == 7 ? 1000 : 250), _ => FinishGo(g, true));
                }
                return;
            }
            var seq = new StringBuilder();
            var total = 0;
            for(var i = 0; i < 8; i++)
            {
                var v = regs[0x04 + i];
                if(v == 0)
                {
                    break;
                }
                if((v & 0x80) != 0)
                {
                    var wait = (v & 0x7F) * 10;
                    total += wait;
                    seq.Append("wait" + wait + "ms ");
                }
                else
                {
                    total += effectMs;
                    seq.Append("#" + v + " ");
                }
            }
            var lib = regs[0x03] & 7;
            var text = "lib" + lib + " " + seq.ToString().Trim();
            if(total == 0)
            {
                regs[0x0C] = 0;
                return;
            }
            PlayCount++;
            LastEffects = text;
            Notify(text);
            playing = true;
            var gen = ++generation;
            machine.ScheduleAction(TimeInterval.FromMilliseconds(total), _ => FinishGo(gen, false));
        }

        private void FinishGo(int gen, bool diag)
        {
            if(gen != generation)
            {
                return;
            }
            playing = false;
            regs[0x0C] = 0;
            if(diag)
            {
                regs[0x00] = 0;
            }
        }

        private void StopPlayback()
        {
            generation++;
            playing = false;
        }

        private void Notify(string text)
        {
            history.Add(string.Format("{0:F3}s {1}", NowSeconds, text));
            if(history.Count > 200)
            {
                history.RemoveAt(0);
            }
            this.Log(LogLevel.Info, "haptic: {0}", text);
            Played?.Invoke(text);
        }

        private readonly byte[] regs = new byte[256];
        private readonly List<string> history = new List<string>();
        private readonly int effectMs;
        private bool playing;
        private byte rtpAmplitude;
        private int generation;
    }
}
