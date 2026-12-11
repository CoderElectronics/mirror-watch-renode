//
// Control surface for the simulated watch: buttons, USB cable, battery, sensors, RTC.
// Usable from the Renode monitor (`watch Click "back"`) and, once StartServer is called, from the
// browser panel / HTTP API (sim/ui/index.html). All state changes are marshalled onto the emulation
// time domain so they are safe to call from the HTTP threads.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public class WatchControl : IPeripheral
    {
        public WatchControl(IMachine machine, SharpLcd lcd, Drv2605L haptics, Bmp581 baro, Lsm6dso32 imu, Rv3028 rtc,
                            Battery battery, NrfClockPower power, Npm1100 pmic, Mx25r6435f extFlash, RttConsole rtt,
                            Button btnDown, Button btnSelect, Button btnUp, Button btnBack)
        {
            this.machine = machine;
            this.lcd = lcd; this.haptics = haptics; this.baro = baro; this.imu = imu; this.rtc = rtc;
            this.battery = battery; this.power = power; this.pmic = pmic; this.extFlash = extFlash; this.rtt = rtt;
            buttons = new Dictionary<string, Button>
            {
                { "down", btnDown }, { "select", btnSelect }, { "up", btnUp }, { "back", btnBack },
            };
            Prime();
        }

        public void Reset() { Prime(); }

        private void Prime()
        {
            // Renode's GPIOTE IN-event channel samples the pin before the pull-up is applied and
            // believes the line is low, so the first press (high -> low) would be a no-change and
            // get swallowed. Cycle every button once after the firmware configured its inputs.
            // The firmware sees a glitch shorter than its 20 ms debounce and ignores it.
            machine.ScheduleAction(TimeInterval.FromMilliseconds(400), _ =>
            {
                foreach(var b in buttons.Values)
                {
                    b.Press();
                    machine.ScheduleAction(TimeInterval.FromMilliseconds(5), __ => b.Release());
                }
            });
        }

        // ---------- buttons ----------
        // Press, hold for holdMs of virtual time, release. The firmware debounces for 20 ms, so a
        // shorter click is ignored just like on the real hardware.
        public void Click(string name, int holdMs = 50)
        {
            var b = Btn(name);
            if(b == null) { return; }
            OnSim(() =>
            {
                b.Press();
                machine.ScheduleAction(TimeInterval.FromMilliseconds((ulong)Math.Max(1, holdMs)), _ => b.Release());
            });
        }

        public void Press(string name) { var b = Btn(name); if(b != null) { OnSim(() => b.Press()); } }
        public void Release(string name) { var b = Btn(name); if(b != null) { OnSim(() => b.Release()); } }
        public void LongPress(string name) { Click(name, 1000); }

        // ---------- environment ----------
        public void Usb(bool plugged) { OnSim(() => power.SetVbus(plugged)); }
        public void BatterySoc(double percent) { battery.Soc = percent; }
        public void BatteryFault(bool fault) { battery.ForceFault = fault; }
        public void BatteryAccel(double factor) { battery.Acceleration = factor; }
        public void BatteryConnected(bool c) { battery.Connected = c; }
        public void Motion(string profile) { imu.Profile = profile; }
        public void Accel(double x, double y, double z) { imu.SetAccel(x, y, z); }
        public void Pressure(double pa) { baro.Pressure = pa; }
        public void Altitude(double m) { baro.SetAltitude(m); }
        public void Temperature(double c) { baro.Temperature = c; }
        public void SetTime(string iso) { rtc.SetTime(iso); }
        public void Reboot() { OnSim(() => machine.RequestReset()); }

        // Swap the external flash contents (littlefs image) and reboot, e.g. after rebuilding a face.
        public void ReloadFlash(string path = "state/ext_flash.bin")
        {
            var full = SimPaths.Resolve(path);
            OnSim(() => { extFlash.LoadImage(full); machine.RequestReset(); });
        }

        public void Screenshot(string path, int scale = 4) { lcd.SavePng(SimPaths.Resolve(path), scale); }
        public string Status() { return Json(); }

        // ---------- HTTP panel ----------
        public void StartServer(int port = 8765)
        {
            if(listener != null)
            {
                return;
            }
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            this.Log(LogLevel.Info, "control panel on http://localhost:{0}/", port);
            var t = new Thread(Accept) { IsBackground = true, Name = "watch-panel" };
            t.Start();
        }

        private void Accept()
        {
            while(true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch(Exception) { return; }
                ThreadPool.QueueUserWorkItem(_ => Serve(c));
            }
        }

        private void Serve(TcpClient c)
        {
            try
            {
                using(c)
                {
                    c.ReceiveTimeout = 3000;
                    var s = c.GetStream();
                    var buf = new byte[8192];
                    var n = s.Read(buf, 0, buf.Length);
                    if(n <= 0) { return; }
                    var req = Encoding.ASCII.GetString(buf, 0, n);
                    var line = req.Substring(0, req.IndexOf('\r') < 0 ? req.Length : req.IndexOf('\r')).Split(' ');
                    if(line.Length < 2) { return; }
                    var target = line[1];
                    var q = target.IndexOf('?');
                    var path = q < 0 ? target : target.Substring(0, q);
                    var args = ParseQuery(q < 0 ? "" : target.Substring(q + 1));
                    string type = "application/json"; byte[] body;
                    try { body = Route(path, args, out type); }
                    catch(Exception e) { type = "application/json"; body = Encoding.UTF8.GetBytes("{\"error\":" + Q(e.Message) + "}"); }
                    var head = "HTTP/1.1 200 OK\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length +
                               "\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
                    var hb = Encoding.ASCII.GetBytes(head);
                    s.Write(hb, 0, hb.Length);
                    s.Write(body, 0, body.Length);
                }
            }
            catch(Exception) { /* client went away */ }
        }

        private byte[] Route(string path, Dictionary<string, string> a, out string type)
        {
            type = "application/json";
            string v;
            switch(path)
            {
            case "/":
                type = "text/html; charset=utf-8";
                return File.ReadAllBytes(SimPaths.Resolve("ui/index.html"));
            case "/lcd.png":
                type = "image/png";
                return lcd.Png(a.TryGetValue("scale", out v) ? int.Parse(v) : 4);
            case "/api/frame":
                // long-poll: returns as soon as the display content changed after `since`
                var since = a.TryGetValue("since", out v) ? long.Parse(v) : -1;
                var seqNow = lcd.WaitForFrame(since, 1500);
                var png = Convert.ToBase64String(lcd.Png(a.TryGetValue("scale", out v) ? int.Parse(v) : 3));
                return Encoding.UTF8.GetBytes("{\"seq\":" + seqNow + ",\"png\":\"" + png + "\"}");
            case "/api/state": return Encoding.UTF8.GetBytes(Json());
            case "/api/log":
                return Encoding.UTF8.GetBytes(LogJson(a.TryGetValue("n", out v) ? int.Parse(v) : 50));
            case "/api/btn":
                var name = a["name"]; var act = a.TryGetValue("action", out v) ? v : "click";
                if(act == "down") { Press(name); }
                else if(act == "up") { Release(name); }
                else { Click(name, a.TryGetValue("ms", out v) ? int.Parse(v) : 50); }
                break;
            case "/api/usb": Usb(a["on"] == "1"); break;
            case "/api/soc": BatterySoc(D(a["v"])); break;
            case "/api/fault": BatteryFault(a["on"] == "1"); break;
            case "/api/battery_accel": BatteryAccel(D(a["v"])); break;
            case "/api/motion": Motion(a["profile"]); break;
            case "/api/pressure": baro.Pressure = D(a["pa"]); break;
            case "/api/altitude": baro.SetAltitude(D(a["m"])); break;
            case "/api/temperature": baro.Temperature = D(a["c"]); break;
            case "/api/time": SetTime(a["iso"]); break;
            case "/api/reboot": Reboot(); break;
            case "/api/reload_flash": ReloadFlash(a.TryGetValue("path", out v) ? v : "state/ext_flash.bin"); break;
            default:
                type = "text/plain";
                return Encoding.UTF8.GetBytes("not found");
            }
            return Encoding.UTF8.GetBytes("{\"ok\":true}");
        }

        private string Json()
        {
            var sb = new StringBuilder("{");
            Func<double, string> f = d => d.ToString("0.###", CultureInfo.InvariantCulture);
            Func<bool, string> b = x => x ? "true" : "false";
            sb.Append("\"time\":" + Q(rtc.TimeString));
            sb.Append(",\"uptime\":" + f(machine.LocalTimeSource.ElapsedVirtualTime.TotalSeconds));
            sb.Append(",\"lcd\":{\"disp\":" + b(lcd.DispOn) + ",\"frames\":" + lcd.FrameCount + ",\"lines\":" + lcd.LinesWritten +
                      ",\"clears\":" + lcd.ClearCount + ",\"vcomHz\":" + f(lcd.VcomHz) + ",\"vcomOk\":" + b(lcd.VcomOk) +
                      ",\"vcomFaults\":" + lcd.VcomFaults + ",\"black\":" + lcd.BlackPixels + ",\"checksum\":" + Q(lcd.Checksum) + "}");
            sb.Append(",\"haptics\":{\"vibrating\":" + b(haptics.Vibrating) + ",\"count\":" + haptics.PlayCount + ",\"last\":" + Q(haptics.LastEffects) + "}");
            sb.Append(",\"battery\":{\"soc\":" + f(battery.Soc) + ",\"mv\":" + f(battery.VoltageMv) + ",\"ma\":" + f(battery.CurrentMa) +
                      ",\"charging\":" + b(battery.Charging) + ",\"full\":" + b(battery.Full) + ",\"fault\":" + b(battery.ForceFault) + "}");
            sb.Append(",\"usb\":" + b(power.Vbus));
            sb.Append(",\"off\":" + b(power.PoweredOff) + ",\"ship\":" + b(pmic.ShipMode));
            sb.Append(",\"baro\":{\"pa\":" + f(baro.Pressure) + ",\"c\":" + f(baro.Temperature) + ",\"conversions\":" + baro.Conversions + "}");
            sb.Append(",\"imu\":{\"profile\":" + Q(imu.Profile) + ",\"on\":" + b(imu.AccelOn) + ",\"fifo\":" + imu.FifoLevel + "}");
            sb.Append(",\"flash\":{\"erases\":" + extFlash.EraseCount + ",\"programs\":" + extFlash.ProgramCount + ",\"dpd\":" + b(extFlash.DeepPowerDown) + "}");
            sb.Append(",\"buttons\":{");
            var first = true;
            foreach(var kv in buttons)
            {
                sb.Append((first ? "" : ",") + Q(kv.Key) + ":" + b(kv.Value.Pressed));
                first = false;
            }
            sb.Append("},\"logLines\":" + rtt.LineCount + "}");
            return sb.ToString();
        }

        private string LogJson(int n)
        {
            var sb = new StringBuilder("{\"total\":" + rtt.LineCount + ",\"lines\":[");
            var lines = rtt.RecentLines(n);
            for(var i = 0; i < lines.Length; i++) { sb.Append((i == 0 ? "" : ",") + Q(lines[i])); }
            return sb.Append("]}").ToString();
        }

        private Button Btn(string name)
        {
            switch((name ?? "").ToLowerInvariant())
            {
            case "1": case "down": return buttons["down"];
            case "2": case "select": case "center": case "enter": return buttons["select"];
            case "3": case "up": return buttons["up"];
            case "4": case "back": return buttons["back"];
            }
            this.Log(LogLevel.Error, "unknown button '{0}' (up, down, select, back)", name);
            return null;
        }

        private void OnSim(Action a)
        {
            machine.HandleTimeDomainEvent<bool>(_ => a(), true, TimeDomainsManager.Instance.GetEffectiveVirtualTimeStamp());
        }

        private static double D(string s) { return double.Parse(s, CultureInfo.InvariantCulture); }

        private static string Q(string s)
        {
            var sb = new StringBuilder("\"");
            foreach(var ch in s ?? "")
            {
                if(ch == '"' || ch == '\\') { sb.Append('\\').Append(ch); }
                else if(ch < 32) { sb.Append(' '); }
                else { sb.Append(ch); }
            }
            return sb.Append('"').ToString();
        }

        private static Dictionary<string, string> ParseQuery(string q)
        {
            var d = new Dictionary<string, string>();
            foreach(var part in q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split(new[] { '=' }, 2);
                d[kv[0]] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
            return d;
        }

        private readonly IMachine machine;
        private readonly SharpLcd lcd; private readonly Drv2605L haptics; private readonly Bmp581 baro; private readonly Lsm6dso32 imu;
        private readonly Rv3028 rtc; private readonly Battery battery; private readonly NrfClockPower power; private readonly Npm1100 pmic;
        private readonly Mx25r6435f extFlash; private readonly RttConsole rtt;
        private readonly Dictionary<string, Button> buttons;
        private TcpListener listener;
    }
}
