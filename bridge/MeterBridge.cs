// .NET Framework 4 / C# 5 / x86. Original assembly is loaded, never rewritten.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.OleDb;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.IO.Ports;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;

internal static class MeterBridge
{
    const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static Assembly asm;
    static Type app;
    static Form main;
    static string dataDir, stateDir, pipeName;
    static bool stopping, sandbox, mobile;
    static Mutex mutex;
    static SerialReconnect reconnect;
    static System.Windows.Forms.Timer reconnectTimer;
    static int serialGeneration;
    static ThteTransport thteReader;
    static string thteFault="";
    static string BindingPath { get { return Path.Combine(stateDir,"serial-binding.json"); } }
    static readonly object gate = new object();
    static readonly Dictionary<string, Dictionary<string, object>> jobs = new Dictionary<string, Dictionary<string, object>>();
    static readonly Dictionary<string, string> viewTypes = new Dictionary<string, string> {
        {"hardware", "WndList"}, {"trend", "TrendChart"}, {"waveform", "ToolConfig"},
        {"meters", "MainMeter"}, {"table", "Tag"}, {"report", "Report"},
        {"history", "HistoryChart"}, {"bar", "RealBar"}, {"system", "WndSet"},
        {"sms", "AlarmSet"}, {"chart_settings", "SetChart"}, {"waveform_settings", "ToolConfigSet"},
        {"add_hardware", "AddHard"}, {"hardware_wizard", "Guide"}, {"delete_records", "ClearDataWnd"}
    };
    static readonly Dictionary<string, string> settingsMap = new Dictionary<string, string> {
        {"record_seconds", "m_SaveTime"}, {"sample_seconds", "AdTime"}, {"language", "m_Language"},
        {"meter_width", "m_MeterWidth"}, {"meter_height", "m_MeterHeight"},
        {"text_color", "m_TextColor"}, {"background_color", "m_BackColor"}, {"font_size", "m_FontSize"},
        {"auto_scale", "m_AutoScaleSize"}, {"maximum", "m_MaxValue"}, {"minimum", "m_MinValue"},
        {"chart_minutes", "m_ChartTime"}, {"chart_color", "CColor"}, {"name_font_size", "NameFontSize"},
        {"transparent_chart", "AutoChartColor"}, {"meter_big_width", "m_MeterBigWidth"}, {"tag_count", "m_TagNums"}
    };
    static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024, RecursionLimit = 128 }; }
    static Dictionary<string, object> Obj(params object[] items) { var d = new Dictionary<string, object>(); for (int i=0;i<items.Length;i+=2) d[(string)items[i]]=items[i+1]; return d; }
    static string Str(Dictionary<string, object> d, string k, string v="") { return d.ContainsKey(k) && d[k]!=null ? Convert.ToString(d[k], CultureInfo.InvariantCulture) : v; }
    static int Int(Dictionary<string, object> d, string k, int v=0) { return d.ContainsKey(k) ? Convert.ToInt32(d[k], CultureInfo.InvariantCulture) : v; }
    static bool Bool(Dictionary<string, object> d, string k, bool v=false) { return d.ContainsKey(k) ? Convert.ToBoolean(d[k], CultureInfo.InvariantCulture) : v; }
    static Dictionary<string, object> Dict(Dictionary<string, object> d, string k) { return d.ContainsKey(k) ? (Dictionary<string, object>)d[k] : new Dictionary<string, object>(); }
    static object Get(object target, string name) { return (target as Type ?? target.GetType()).GetField(name, BF).GetValue(target is Type ? null : target); }
    static void Set(object target, string name, object value) { var f=(target as Type ?? target.GetType()).GetField(name,BF); if(f==null) throw new ArgumentException("Unknown field "+name); f.SetValue(target is Type ? null : target, ConvertValue(value,f.FieldType)); }
    static object ConvertValue(object value, Type type) {
        if(type==typeof(Color)) return Color.FromArgb(Convert.ToInt32(value));
        if(type==typeof(DateTime)) return DateTime.Parse(Convert.ToString(value),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind).ToLocalTime();
        if(type.IsEnum) return value is string ? Enum.Parse(type,(string)value,true) : Enum.ToObject(type,value);
        return value == null ? null : Convert.ChangeType(value,type,CultureInfo.InvariantCulture);
    }
    static object Call(object target, string name, params object[] args) {
        var t=target as Type ?? target.GetType();
        var m=t.GetMethods(BF).FirstOrDefault(method=>method.Name==name && method.GetParameters().Length==args.Length && method.GetParameters().Select((p,i)=>args[i]==null || p.ParameterType.IsInstanceOfType(args[i])).All(match=>match));
        if(m==null) throw new MissingMethodException(t.FullName,name);
        try { return m.Invoke(target is Type ? null : target,args); } catch(TargetInvocationException e) { throw e.InnerException ?? e; }
    }
    static Dictionary<string,object> Scalars(object value) {
        var d=new Dictionary<string,object>(); foreach(var f in value.GetType().GetFields(BF))
            if(f.FieldType.IsPrimitive || f.FieldType==typeof(string) || f.FieldType==typeof(decimal)) d[f.Name]=f.GetValue(value);
        return d;
    }
    static Array Hard { get { return (Array)Get(app,"m_Hard"); } }
    static int HardIndex(int id) { for(int i=0;i<Hard.Length;i++) if((int)Get(Hard.GetValue(i),"ID")==id) return i; throw new ArgumentException("Hardware ID does not exist"); }
    static int ParamIndex(object hard,int id) { var a=(Array)Get(hard,"m_HardCS"); for(int i=0;i<(int)Get(hard,"ParmNums");i++) if((int)Get(a.GetValue(i),"ID")==id) return i; throw new ArgumentException("Parameter ID does not exist on this hardware"); }
    static void RequireStopped() { if((int)Get(app,"m_StartServer")!=0 || (reconnect!=null && reconnect.Wanted)) throw new InvalidOperationException("Stop acquisition and cancel any pending USB auto-resume before editing device configuration"); }
    static string Backup(string label) {
        string dir=Path.Combine(stateDir,"backups",DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-"+label); Directory.CreateDirectory(dir);
        foreach(string p in Directory.GetFiles(dataDir,(label=="manual" || label=="before-restore")?"*.bda":"Meters.bda")) File.Copy(p,Path.Combine(dir,Path.GetFileName(p)),false);
        return dir;
    }
    static void Log(string msg) { try { File.AppendAllText(Path.Combine(stateDir,"bridge.log"),DateTimeOffset.Now.ToString("o")+" "+msg+Environment.NewLine,Encoding.UTF8); } catch {} }
    static void SaveJob(Dictionary<string,object> job) {try{string path=Path.Combine(stateDir,"op-"+(string)job["operation_id"]+".json"),tmp=path+".tmp";File.WriteAllText(tmp,Json().Serialize(job),Encoding.UTF8);if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);}catch(Exception e){Log("operation journal: "+e.Message);}}
    static string Key(string path) { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).TrimEnd('\\').ToLowerInvariant()))).Replace("-","").Substring(0,24).ToLowerInvariant(); }

    [STAThread]
    static int Main(string[] args) {
        try {
            Console.OutputEncoding=new UTF8Encoding(false); Console.InputEncoding=new UTF8Encoding(false);
            if(args.Length>0 && args[0]=="--db") { Console.WriteLine(Json().Serialize(Db(Json().Deserialize<Dictionary<string,object>>(Console.In.ReadToEnd())))); return 0; }
            var options=new Dictionary<string,string>(); for(int i=0;i<args.Length;i+=2) options.Add(args[i],args[i+1]);
            dataDir=Path.GetFullPath(options["--data-dir"]); stateDir=Path.GetFullPath(options["--state-dir"]); sandbox=options.ContainsKey("--sandbox") && options["--sandbox"]=="true";
            Directory.CreateDirectory(stateDir); pipeName="thyb-meter-"+Key(dataDir);
            bool fresh; mutex=new Mutex(true,"Local\\"+WindowsIdentity.GetCurrent().User.Value+"-"+pipeName,out fresh);
            if(!fresh) throw new InvalidOperationException("A bridge already owns this data directory");
            foreach(var p in Process.GetProcessesByName("ThybMeterManager")) { try { if(Path.GetDirectoryName(p.MainModule.FileName).Equals(dataDir,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Original application is still running; close it normally before bridge launch"); } catch(Win32Exception) { throw new InvalidOperationException("Cannot inspect an existing original process"); } }
            Environment.CurrentDirectory=dataDir;
            asm=Assembly.LoadFrom(Path.GetFullPath(options["--exe"])); app=asm.GetType("ThybMeterManager.App",true);
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            main=(Form)Activator.CreateInstance(asm.GetType("ThybMeterManager.MainFrame",true)); Set(app,"pMainFrame",main);
            main.Load-=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),main,main.GetType().GetMethod("MainFrame_Load",BF));
            main.FormClosing-=(FormClosingEventHandler)Delegate.CreateDelegate(typeof(FormClosingEventHandler),main,main.GetType().GetMethod("Fm_FormClosing",BF));
            var web=(ToolStripMenuItem)Get(main,"StartApp"); web.Click-=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),main,main.GetType().GetMethod("启动WebToolStripMenuItem_Click",BF));
            web.Click+=delegate { SetMobile(!mobile); }; web.Checked=false;
            InitializeReconnect();
            main.Load+=delegate { Set(main,"m_CurAddCount",100000); Call(app,"LoadAlarmInfo"); Control.CheckForIllegalCrossThreadCalls=false; };
            main.Shown+=delegate {
                File.WriteAllText(Path.Combine(stateDir,"session.json"),Json().Serialize(Obj("pid",Process.GetCurrentProcess().Id,"pipe",pipeName,"data_dir",dataDir,"sandbox",sandbox,"version","1.2.0")),Encoding.UTF8);
                var thread=new Thread(PipeLoop); thread.IsBackground=true; thread.Start(); Log("ready "+dataDir);
                if(!sandbox) { RefreshReconnect(); reconnectTimer.Start(); }
            };
            main.FormClosing+=delegate {
                stopping=true; if(reconnectTimer!=null) {reconnectTimer.Stop();reconnectTimer.Dispose();} StopThteReader(); try { Call(main,"StopServer"); } catch {} StopMobile();
                foreach(var f in Application.OpenForms.Cast<Form>().ToArray()) if(f!=main) f.Close();
                Log("normal shutdown");
            };
            Application.ThreadException+=delegate(object sender,ThreadExceptionEventArgs e) { Log("UI error "+e.Exception); };
            Application.Run(main); return 0;
        } catch(Exception e) { try { Console.Error.WriteLine(e); if(stateDir!=null) Log("fatal "+e); } catch {} return 1; }
        finally { if(mutex!=null) { try { mutex.ReleaseMutex(); } catch {} mutex.Dispose(); } }
    }

    static void PipeLoop() {
        while(!stopping) try {
            var acl=new PipeSecurity(); acl.SetAccessRuleProtection(true,false); acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,PipeAccessRights.FullControl,AccessControlType.Allow));
            using(var pipe=new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.None,65536,65536,acl)) {
                pipe.WaitForConnection();
                using(var reader=new StreamReader(pipe,new UTF8Encoding(false),false,65536,true))
                using(var writer=new StreamWriter(pipe,new UTF8Encoding(false),65536,true) { AutoFlush=true }) {
                    string line=reader.ReadLine(); if(line==null) continue;
                    var req=Json().Deserialize<Dictionary<string,object>>(line); string id=Str(req,"request_id",Guid.NewGuid().ToString("N"));Guid parsedId;if(!Guid.TryParse(id,out parsedId))throw new ArgumentException("request_id must be a UUID");
                    Dictionary<string,object> job;
                    lock(gate) {
                        if(!jobs.TryGetValue(id,out job)) {
                            job=Obj("operation_id",id,"status","queued"); jobs[id]=job;SaveJob(job);
                            var captured=job;
                            main.BeginInvoke((MethodInvoker)delegate {
                                lock(gate) {captured["status"]="running";SaveJob(captured);}
                                try { object result=Dispatch(Str(req,"command"),Dict(req,"params")); lock(gate) { captured["result"]=result; captured["status"]="complete"; } }
                                catch(Exception e) { lock(gate) { captured["error"]=e.GetType().Name+": "+e.Message; captured["status"]="failed"; } Log("request "+id+" "+e); }
                                lock(gate) SaveJob(captured);
                            });
                        }
                    }
                    for(int i=0;i<240;i++) { lock(gate) { if((string)job["status"]=="complete" || (string)job["status"]=="failed") break; } Thread.Sleep(25); }
                    lock(gate) writer.WriteLine(Json().Serialize(job));
                }
            }
        } catch(Exception e) { if(!stopping) { Log("pipe "+e.Message); Thread.Sleep(100); } }
    }

    static object Dispatch(string command, Dictionary<string,object> p) {
        switch(command) {
        case "status": return Obj("version","1.2.0","pid",Process.GetCurrentProcess().Id,"data_dir",dataDir,"sandbox",sandbox,"acquiring",(int)Get(app,"m_StartServer")==1,"mobile_enabled",mobile,"serial_ports",SerialPort.GetPortNames(),"serial_binding",BindingStatus(),"serial_transport",thteReader==null?null:thteReader.Snapshot(),"serial_connections",((SerialPort[])Get(main,"serialPort")).Where(s=>s.PortName!="COM100").Select(s=>Obj("port",s.PortName,"open",s.IsOpen,"baud",s.BaudRate,"dtr",s.DtrEnable,"rts",s.RtsEnable)).ToArray(),"window",main.Text,"settings",Settings(),"hardware",Hardware());
        case "thte_fixture": {
            if(!sandbox)throw new InvalidOperationException("THTE fixtures require sandbox");
            int id=Int(p,"hardware_id");if(!CanUseThte(id))throw new ArgumentException("Not an isolated read-only eight-channel THTE");
            var bytes=((IEnumerable)p["frame"]).Cast<object>().Select(Convert.ToByte).ToArray();Set(app,"m_StartServer",1);ApplyThteFrame(id,bytes);return Channels(Obj("hardware_id",id));
        }
        case "serial_binding": return ConfigureBinding(p);
        case "reconnect_fixture": {
            if(!sandbox)throw new InvalidOperationException("Reconnect fixtures require sandbox");RequireStopped();
            var previous=reconnect.Binding;try {
                reconnect.Binding=new SerialBinding {enabled=true,hardware_id=Int(p,"hardware_id"),vendor_product="VID_1A86&PID_7523",serial_number=""};
                var devices=((IEnumerable)p["ports"]).Cast<object>().Select(port=>new UsbSerialDevice {port=Convert.ToString(port),vendor_product="VID_1A86&PID_7523",instance_id="fixture"}).ToArray();
                if(Bool(p,"reset_runtime")) {
                    Set(app,"m_Hard0",149);Set(app,"m_HardMode0",1);var buffers=(Array)Get(app,"m_ComportBuffer");object buffer=buffers.GetValue(0);Set(buffer,"DataLen",5);buffers.SetValue(buffer,0);
                    int index=HardIndex(Int(p,"hardware_id"));object h=Hard.GetValue(index);Set(h,"m_CurParmnums",8);Hard.SetValue(h,index);ResetSerialRuntime();
                }
                reconnect.Tick(devices,DateTime.UtcNow);return Obj("status",BindingStatus(),"hardware",Hardware(),"runtime",Obj("hard0",Get(app,"m_Hard0"),"mode0",Get(app,"m_HardMode0"),"buffer_lengths",((Array)Get(app,"m_ComportBuffer")).Cast<object>().Select(b=>Get(b,"DataLen")).ToArray()));
            } finally {reconnect.Binding=previous;reconnect.Wanted=false;reconnect.Tick(new UsbSerialDevice[0],DateTime.UtcNow);}
        }
        case "ports": {bool probe=Bool(p,"probe");if(probe)RequireStopped();return SerialPort.GetPortNames().Select(port=>{var d=Obj("port",port);if(probe)using(var serial=new SerialPort(port)){try{serial.Open();d["available"]=true;}catch(Exception e){d["available"]=false;d["error"]=e.Message;}}return d;}).ToArray();}
        case "drivers": return ((Array)Get(app,"m_DriverInfo")).Cast<object>().Where(x=>(int)Get(x,"IsUse")!=0).Select(Scalars).ToArray();
        case "hardware": return Hardware();
        case "hardware_save": return SaveHardware(p);
        case "hardware_delete": RequireStopped(); {string b=Backup("hardware-delete"); Call(app,"DeleteHard",HardIndex(Int(p,"hardware_id"))); CloseChildren(); return Obj("backup",b,"hardware",Hardware());}
        case "hardware_clear": RequireStopped(); {string b=Backup("hardware-clear"); Call(app,"ClearHard"); CloseChildren(); return Obj("backup",b,"hardware",Hardware());}
        case "channels": return Channels(p);
        case "channel_save": return SaveChannel(p,false);
        case "parameter_write": return SaveChannel(p,true);
        case "write_status": return WriteStatus(p);
        case "acquisition": if(Str(p,"action")=="start") StartAcquisition(); else if(Str(p,"action")=="stop") StopAcquisition(); else throw new ArgumentException("action must be start or stop"); return Dispatch("status",p);
        case "settings": if(p.ContainsKey("changes")) SaveSettings(Dict(p,"changes")); return Settings();
        case "view_open": return ViewInfo(OpenView(Str(p,"view")));
        case "view_action": return ViewAction(p);
        case "ui_catalog": return Application.OpenForms.Cast<Form>().Select(f=>Describe(f,"",0)).ToArray();
        case "ui_action": return UiAction(p);
        case "serial_monitor": { var box=(RichTextBox)Get(main,"ComListInfo"); if(p.ContainsKey("visible")) box.Visible=Bool(p,"visible"); return Obj("visible",box.Visible,"text",Tail(box.Text,Int(p,"max_chars",20000))); }
        case "alarms": { var box=(RichTextBox)Get(main,"AlarmBox"); if(p.ContainsKey("visible")) box.Visible=Bool(p,"visible"); if(Bool(p,"acknowledge")) Set(main,"m_AlrmCount",0); return Obj("visible",box.Visible,"text",Tail(box.Text,Int(p,"max_chars",20000))); }
        case "sms_settings": if(p.ContainsKey("phones")) {var phones=((IEnumerable)p["phones"]).Cast<object>().Select(x=>Convert.ToString(x)).ToArray(); if(phones.Length>5) throw new ArgumentException("At most five phone numbers"); if(Str(p,"port")=="") throw new ArgumentException("port is required"); string b=Backup("sms-settings"); for(int i=0;i<5;i++) ((string[])Get(app,"m_PhoneNumber"))[i]=i<phones.Length?phones[i]:""; Set(app,"m_AlarmComport",Str(p,"port")); PersistAlarm(); return Obj("backup",b,"port",Get(app,"m_AlarmComport"),"phones",Get(app,"m_PhoneNumber")); } return Obj("port",Get(app,"m_AlarmComport"),"phones",Get(app,"m_PhoneNumber"));
        case "sms_test": return SmsTest(p);
        case "mobile": SetMobile(Bool(p,"enabled")); return Obj("enabled",mobile,"port",8080);
        case "screenshot": return Capture(p);
        case "print": return Print(p);
        case "close": {var shutdown=new System.Windows.Forms.Timer {Interval=500};shutdown.Tick+=delegate {shutdown.Stop();shutdown.Dispose();main.Close();};shutdown.Start();return Obj("closing",true);}
        case "layout": return Layout(p);
        case "backup": RequireStopped(); return Obj("backup",Backup("manual"));
        case "restore": return Restore(p);
        case "replay": return Replay(p);
        default: throw new ArgumentException("Unknown bridge command: "+command);
        }
    }
    static void InitializeReconnect() {
        reconnect=new SerialReconnect {
            IsRunning=delegate {return (int)Get(app,"m_StartServer")==1;},
            HasPendingWrite=delegate {return Hard.Cast<object>().Where(h=>(int)Get(h,"IsUse")==1).Any(h=>((Array)Get(h,"m_HardCS")).Cast<object>().Take((int)Get(h,"ParmNums")).Any(c=>(int)Get(c,"CSbWriteValue")!=0));},
            ConfiguredPort=delegate {return (string)Get(Hard.GetValue(HardIndex(reconnect.Binding.hardware_id)),"Comport");},
            IsUnhealthy=delegate {object h=Hard.GetValue(HardIndex(reconnect.Binding.hardware_id));return (int)Get(h,"ErrorNum")>=8 || !((SerialPort[])Get(main,"serialPort")).Any(s=>s.PortName==(string)Get(h,"Comport") && s.IsOpen);},
            Stop=delegate {StopThteReader();Call(main,"StopServer");for(int i=0;i<Hard.Length;i++) {object h=Hard.GetValue(i);Set(h,"ErrorNum",10);Hard.SetValue(h,i);}},
            Start=delegate {
                if(sandbox)throw new InvalidOperationException("Real serial acquisition is disabled in sandbox");
                if(Hard.Cast<object>().Where(h=>(int)Get(h,"IsUse")==1).Any(h=>((Array)Get(h,"m_HardCS")).Cast<object>().Take((int)Get(h,"ParmNums")).Any(c=>(int)Get(c,"RegType")!=0))) throw new InvalidOperationException("Automatic reconnect supports read-only measurement drivers; disable USB binding before using writable drivers");
                var absent=Hardware().Where(h=>(int)h["DriverType"]==0 && !SerialPort.GetPortNames().Contains((string)h["Comport"],StringComparer.OrdinalIgnoreCase)).ToArray();
                if(absent.Length>0) throw new InvalidOperationException("Configured serial port is missing: "+String.Join(",",absent.Select(h=>(string)h["Comport"])));
                // Check access before asking the original timers to open it. No frames are sent here.
                object bound=Hard.GetValue(HardIndex(reconnect.Binding.hardware_id));
                bool persistent=CanUseThte(reconnect.Binding.hardware_id);
                if(!persistent)using(var probe=new SerialPort((string)Get(bound,"Comport"),(int)Get(bound,"Baud"),(Parity)(int)Get(bound,"CrcBit"),(int)Get(bound,"Bit"),(StopBits)(int)Get(bound,"StopBit"))) {probe.DtrEnable=true;probe.RtsEnable=true;probe.Open();}
                ResetSerialRuntime();Log("USB open fresh serial runtime "+Get(bound,"Comport")+" generation "+serialGeneration);
                Call(main,"StartMenuItem_Click",null,EventArgs.Empty);
                if(persistent)StartThteReader(reconnect.Binding.hardware_id);
            },
            Remap=delegate(string port) {
                if((int)Get(app,"m_StartServer")!=0)throw new InvalidOperationException("Internal remap requires paused acquisition");int index=HardIndex(reconnect.Binding.hardware_id);object h=Hard.GetValue(index);
                if((int)Get(h,"IsUse")!=1 || (int)Get(h,"DriverType")!=0) throw new InvalidOperationException("Bound serial hardware is no longer enabled");
                string backup=Backup("usb-port-remap");UpdateTable("Hard",reconnect.Binding.hardware_id,Obj("Comport",port));Set(h,"Comport",port);Hard.SetValue(h,index);Log("USB port remap backup "+backup);
            }, Log=Log
        };
        if(!sandbox && File.Exists(BindingPath)) reconnect.Binding=Json().Deserialize<SerialBinding>(File.ReadAllText(BindingPath,Encoding.UTF8));
        foreach(var item in new[]{new[]{"StartMenuItem","StartMenuItem_Click"},new[]{"ToolStart","ToolStart_Click"},new[]{"StopMenuItem","StopMenuItem_Click"},new[]{"ToolStop","ToolStop_Click"}}) {
            var control=(ToolStripItem)Get(main,item[0]);control.Click-=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),main,main.GetType().GetMethod(item[1],BF));
            bool start=item[0]=="StartMenuItem" || item[0]=="ToolStart";
            control.Click+=delegate {try {if(start) StartAcquisition();else StopAcquisition();} catch(Exception error) {Log("acquisition control: "+error.Message);MessageBox.Show(main,error.Message,"采集操作",MessageBoxButtons.OK,MessageBoxIcon.Warning);}};
        }
        reconnectTimer=new System.Windows.Forms.Timer {Interval=2000};reconnectTimer.Tick+=delegate {RefreshReconnect();};
    }
    static void RefreshReconnect() {
        if(sandbox || reconnect.Binding==null || !reconnect.Binding.enabled || stopping) return;
        try {reconnect.Tick(UsbSerialInventory.Read(),DateTime.UtcNow);} catch(Exception error) {reconnect.InventoryFailed(error);}
        UpdateReconnectUi();
    }
    static bool CanUseThte(int hardwareId) {
        if(Hardware().Length!=1)return false;object h=Hard.GetValue(HardIndex(hardwareId));
        if((int)Get(h,"DiverId")!=14 || (int)Get(h,"DriverType")!=0 || (int)Get(h,"HardMaxChannel")!=8 || (int)Get(h,"ParmNums")!=8)return false;
        var cs=(Array)Get(h,"m_HardCS");for(int i=0;i<8;i++){object c=cs.GetValue(i);if((int)Get(c,"RegType")!=0 || (int)Get(c,"RegAddr")!=i || (int)Get(c,"FunctionCode")!=4 || (int)Get(c,"RegLen")!=(i==0?8:0))return false;}
        return true;
    }
    static void ApplyThteFrame(int hardwareId,byte[] bytes) {
        int index=HardIndex(hardwareId);object h=Hard.GetValue(index);byte[] frame;string error;int bad=0;
        if(!ThteFrames.Extract(new List<byte>(bytes),(int)Get(h,"Addr"),out frame,out error,ref bad) || frame==null)throw new InvalidOperationException("Invalid addressed THTE response: "+error);
        Set(h,"m_CurParmnums",0);Set(h,"ComportIndex",0);Hard.SetValue(h,index);
        var buffers=(Array)Get(app,"m_ComportBuffer");object buffer=buffers.GetValue(0);Array.Copy(frame,(byte[])Get(buffer,"TempBuffer"),frame.Length);Set(buffer,"DataLen",frame.Length);buffers.SetValue(buffer,0);
        Call(main,"ReciveCom",index);thteFault="";
    }
    static void StartThteReader(int hardwareId) {
        // Keep the original GUI/record timer, but detach the original serial
        // polling timers which close and reopen the port every cycle.
        for(int i=1;i<=6;i++)((System.Windows.Forms.Timer)Get(main,"timer"+i)).Stop();
        object h=Hard.GetValue(HardIndex(hardwareId));var ports=(SerialPort[])Get(main,"serialPort");ports[0].Dispose();
        ThteTransport reader=null;
        reader=new ThteTransport((string)Get(h,"Comport"),(int)Get(h,"Baud"),(int)Get(h,"Bit"),(Parity)(int)Get(h,"CrcBit"),(StopBits)(int)Get(h,"StopBit"),(int)Get(h,"Addr"),
            frame=>PostThte(reader,delegate {ApplyThteFrame(hardwareId,frame);}),
            error=>PostThte(reader,delegate {int index=HardIndex(hardwareId);object failed=Hard.GetValue(index);Set(failed,"ErrorNum",10);Hard.SetValue(failed,index);if(thteFault!=error){thteFault=error;Log("THTE transport "+error);}}));
        reader.PollMilliseconds=Math.Max(1000,(int)Get(app,"AdTime")*1000);ports[0]=reader.Port;thteReader=reader;reader.Start();
        Call(main,"AddSendInfo","THTE persistent read: "+BitConverter.ToString(ThteFrames.Request((int)Get(h,"Addr")))+"\n");Log("THTE persistent transport started "+Get(h,"Comport"));
    }
    static void PostThte(ThteTransport reader,Action action) {
        if(stopping)return;try{main.BeginInvoke((Action)delegate {if(!stopping && thteReader==reader && (int)Get(app,"m_StartServer")==1)action();});}catch(InvalidOperationException){}
    }
    static void StopThteReader() {
        var reader=thteReader;if(reader==null)return;thteReader=null;reader.Dispose();
        var ports=(SerialPort[])Get(main,"serialPort");if(Object.ReferenceEquals(ports[0],reader.Port)){ports[0]=new SerialPort((IContainer)Get(main,"components"));Call(main,"InitCOM",0,"COM100");}
        Log("THTE persistent transport stopped");
    }
    static void ResetSerialRuntime() {
        if((int)Get(app,"m_StartServer")!=0)throw new InvalidOperationException("Serial runtime reset requires paused acquisition");
        var ports=(SerialPort[])Get(main,"serialPort");var buffers=(Array)Get(app,"m_ComportBuffer");
        for(int i=0;i<ports.Length;i++) {
            try {ports[i].Dispose();}catch(Exception error) {Log("old serial dispose: "+error.Message);}
            ports[i]=new SerialPort((IContainer)Get(main,"components"));Call(main,"InitCOM",i,"COM100");
            int slot=i;var original=(SerialDataReceivedEventHandler)Delegate.CreateDelegate(typeof(SerialDataReceivedEventHandler),main,main.GetType().GetMethod("Drc"+(i+1),BF));
            ports[i].DataReceived+=delegate(object sender,SerialDataReceivedEventArgs args) {if(Object.ReferenceEquals(sender,ports[slot])) original(sender,args);};
            object buffer=buffers.GetValue(i);Set(buffer,"DataLen",0);var bytes=Get(buffer,"TempBuffer") as byte[];if(bytes!=null)Array.Clear(bytes,0,bytes.Length);buffers.SetValue(buffer,i);
            Set(app,"m_Hard"+i,0);Set(app,"m_HardMode"+i,0);Set(app,"m_IsReset"+i,0);
        }
        for(int i=0;i<Hard.Length;i++){object h=Hard.GetValue(i);Set(h,"m_CurParmnums",0);Set(h,"ErrorNum",10);Hard.SetValue(h,i);}
        serialGeneration++;
    }
    static void UpdateReconnectUi() {
        bool waiting=reconnect.Wanted && !reconnect.IsRunning();
        if(waiting) {((ToolStripItem)Get(main,"StopMenuItem")).Enabled=true;((ToolStripItem)Get(main,"ToolStop")).Enabled=true;}
        string text=main.Text;int marker=text.IndexOf(" [USB:",StringComparison.Ordinal);if(marker>=0)text=text.Substring(0,marker);
        if(reconnect.Binding!=null && reconnect.Binding.enabled && reconnect.State!="monitoring" && reconnect.State!="ready" && reconnect.State!="stopped") {
            var labels=new Dictionary<string,string>{{"device_missing","等待巡检仪插入"},{"ambiguous","同型号USB存在歧义，已暂停"},{"connecting","等待仪表响应"},{"retry_wait","等待串口恢复"},{"inventory_error","USB识别失败，已暂停"},{"write_outcome_unknown","写入结果未知，已暂停"}};
            text+=" [USB:"+(labels.ContainsKey(reconnect.State)?labels[reconnect.State]:reconnect.State)+"]";
        }
        main.Text=text;
    }
    static void StartAcquisition() {
        if(sandbox) throw new InvalidOperationException("Real serial acquisition is disabled in sandbox");
        if(reconnect.Binding!=null && reconnect.Binding.enabled) {reconnect.RequestStart();RefreshReconnect();}
        else {var absent=Hardware().Where(h=>(int)h["DriverType"]==0 && !SerialPort.GetPortNames().Contains((string)h["Comport"],StringComparer.OrdinalIgnoreCase));if(absent.Any())throw new InvalidOperationException("Configured serial port is missing");Call(main,"StartMenuItem_Click",null,EventArgs.Empty);}
    }
    static void StopAcquisition() {reconnect.RequestStop();UpdateReconnectUi();}
    static object BindingStatus() {return Obj("binding",reconnect.Binding,"state",reconnect.State,"error",reconnect.Error,"resume_requested",reconnect.Wanted,"write_blocked",reconnect.WriteBlocked,"resolved_port",reconnect.ResolvedPort,"serial_generation",serialGeneration,"last_checked_utc",reconnect.LastChecked==DateTime.MinValue?null:reconnect.LastChecked.ToString("o"));}
    static object ConfigureBinding(Dictionary<string,object> p) {
        string action=Str(p,"action","status");
        if(action=="status") return Obj("status",BindingStatus(),"devices",UsbSerialInventory.Read());
        if(action!="bind" && action!="disable") throw new ArgumentException("action must be status, bind or disable");
        if(sandbox) throw new InvalidOperationException("USB binding is disabled in sandbox");
        RequireStopped();SerialBinding binding;
        if(action=="bind") {
            int id=Int(p,"hardware_id");object h=Hard.GetValue(HardIndex(id));if((int)Get(h,"IsUse")!=1 || (int)Get(h,"DriverType")!=0)throw new ArgumentException("Enabled serial hardware is required");
            var device=UsbSerialInventory.Read().SingleOrDefault(d=>String.Equals(d.port,Str(p,"port"),StringComparison.OrdinalIgnoreCase));if(device==null)throw new ArgumentException("Select a present USB serial port");
            binding=new SerialBinding {enabled=true,hardware_id=id,vendor_product=device.vendor_product,serial_number=device.unique_serial?device.serial_number:"",bound_instance_id=device.instance_id};
            string match; if(SerialReconnect.Resolve(binding,UsbSerialInventory.Read(),out match)==null)throw new InvalidOperationException("USB identity is ambiguous; disconnect other identical adapters before binding");
        } else binding=new SerialBinding {enabled=false};
        if(File.Exists(BindingPath)) {string b=Path.Combine(stateDir,"backups",DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-serial-binding");Directory.CreateDirectory(b);File.Copy(BindingPath,Path.Combine(b,"serial-binding.json"));}
        string temp=BindingPath+".tmp";File.WriteAllText(temp,Json().Serialize(binding),Encoding.UTF8);if(File.Exists(BindingPath))File.Replace(temp,BindingPath,null);else File.Move(temp,BindingPath);
        reconnect.Binding=binding;reconnect.Wanted=false;reconnect.WriteBlocked=false;if(binding.enabled) RefreshReconnect();else reconnect.Tick(new UsbSerialDevice[0],DateTime.UtcNow);UpdateReconnectUi();return BindingStatus();
    }
    static string Tail(string s,int count) { count=Math.Max(0,Math.Min(count,200000)); return s.Length>count?s.Substring(s.Length-count):s; }
    static Dictionary<string,object>[] Hardware() { return Hard.Cast<object>().Select((h,i)=>new{Value=h,Index=i}).Where(h=>(int)Get(h.Value,"IsUse")==1).Select(h=>{var d=Scalars(h.Value);d["record_slot"]=h.Index+1;return d;}).ToArray(); }
    static object Channels(Dictionary<string,object> p) {
        var rows=new List<object>(); int id=Int(p,"hardware_id",0); long now=DateTimeOffset.UtcNow.ToUnixSecondsCompat();
        for(int h=0;h<Hard.Length;h++) { object hard=Hard.GetValue(h); if((int)Get(hard,"IsUse")!=1 || (id!=0 && (int)Get(hard,"ID")!=id)) continue;
            var a=(Array)Get(hard,"m_HardCS"); for(int i=0;i<(int)Get(hard,"ParmNums");i++) { object cs=a.GetValue(i); var row=Scalars(cs); long time=Convert.ToInt64(Get(cs,"UpdateTime")); int errors=(int)Get(hard,"ErrorNum"); bool good=(int)Get(app,"m_StartServer")==1 && errors<8 && time>0 && now-time<Math.Max(10,(int)Get(app,"AdTime")*3+5);
                row["hardware_id"]=Get(hard,"ID"); row["channel_index"]=i; row["quality"]=errors>=8?"error":good?"good":"stale"; row["value"]=good?Get(cs,"CSValue"):null; row["writable"]=(int)Get(cs,"RegType")!=0; row["error_count"]=errors; rows.Add(row);
            }
        } return rows;
    }
    static object SaveHardware(Dictionary<string,object> p) {
        RequireStopped(); int id=Int(p,"hardware_id"); bool create=id==0; int index=create?(int)Call(app,"FindFristHard"):HardIndex(id);
        if(index<0) throw new InvalidOperationException("No free hardware slots"); object h=Hard.GetValue(index); var changes=Dict(p,"changes");
        string[] allowed={"HardName","Comport","Baud","Bit","StopBit","CrcBit","Addr","DiverId","HardMaxChannel"};
        foreach(var kv in changes) { if(!allowed.Contains(kv.Key)) throw new ArgumentException("Unknown hardware field "+kv.Key); Set(h,kv.Key,kv.Value); }
        string name=Convert.ToString(Get(h,"HardName")); if(String.IsNullOrWhiteSpace(name)) throw new ArgumentException("Hardware name is required");
        foreach(object other in Hard) if((int)Get(other,"IsUse")==1 && (int)Get(other,"ID")!=(int)Get(h,"ID") && (string)Get(other,"HardName")==name) throw new ArgumentException("Hardware name already exists");
        if(!System.Text.RegularExpressions.Regex.IsMatch((string)Get(h,"Comport"),"^COM[1-9][0-9]*$",System.Text.RegularExpressions.RegexOptions.IgnoreCase)) throw new ArgumentException("Invalid COM port");
        if((int)Get(h,"Baud")<=0 || (int)Get(h,"Addr")<1 || (int)Get(h,"Addr")>247 || !new[]{1,2}.Contains((int)Get(h,"StopBit")) || (int)Get(h,"Bit")<5 || (int)Get(h,"Bit")>8 || (int)Get(h,"CrcBit")<0 || (int)Get(h,"CrcBit")>4) throw new ArgumentException("Invalid serial settings or device address");
        var driver=((Array)Get(app,"m_DriverInfo")).Cast<object>().FirstOrDefault(d=>(int)Get(d,"ID")==Convert.ToInt32(Get(h,"DiverId")) && (int)Get(d,"IsUse")!=0);
        if(driver==null) throw new ArgumentException("Unknown driver ID");
        if((int)Get(h,"HardMaxChannel")<1 || (int)Get(h,"HardMaxChannel")>Convert.ToInt32(Get(driver,"MaxChannel"))) throw new ArgumentException("Channel count exceeds driver capability");
        bool newDriver=create || (int)Get(Hard.GetValue(index),"DiverId")!=(int)Get(h,"DiverId"); Set(h,"DriverType",Get(driver,"DriverType")); Set(h,"IsUse",1);
        string b=Backup("hardware-save");
        UpdateTable("Hard",(int)Get(h,"ID"),allowed.ToDictionary(k=>k,k=>Get(h,k)).Concat(new[]{new KeyValuePair<string,object>("DriverType",Get(h,"DriverType")),new KeyValuePair<string,object>("IsUse",1)}).ToDictionary(x=>x.Key,x=>x.Value));
        Hard.SetValue(h,index); if(newDriver) Call(app,"AddHardCS",(int)Get(h,"ID")); CloseChildren(); return Obj("hardware",Scalars(Hard.GetValue(index)),"backup",b);
    }
    static object SaveChannel(Dictionary<string,object> p,bool write) {
        int hi=HardIndex(Int(p,"hardware_id")); object h=Hard.GetValue(hi); var a=(Array)Get(h,"m_HardCS"); int pi=ParamIndex(h,Int(p,"parameter_id")); object cs=a.GetValue(pi);
        if(write) {
            if((int)Get(cs,"RegType")==0) throw new InvalidOperationException("Read-only measurement point");
            if(sandbox && !Bool(p,"simulate")) throw new InvalidOperationException("Only simulated writes allowed in sandbox");
            if((int)Get(app,"m_StartServer")==0 && !sandbox) throw new InvalidOperationException("Acquisition must be running for a parameter write");
            if((int)Get(cs,"CSbWriteValue")!=0) throw new InvalidOperationException("A write is already pending; query it before submitting again");
            double value=Convert.ToDouble(p["value"],CultureInfo.InvariantCulture); if(Double.IsNaN(value)||Double.IsInfinity(value)||value<Convert.ToDouble(Get(cs,"MinValue"))||value>Convert.ToDouble(Get(cs,"MaxValue"))) throw new ArgumentOutOfRangeException("value");
            Set(cs,"CSWriteValue",value); Set(cs,"CSbWriteValue",1); a.SetValue(cs,pi);
            return Obj("status","submitted","hardware_id",Int(p,"hardware_id"),"parameter_id",Int(p,"parameter_id"),"requested_value",value,"submitted_at",DateTimeOffset.Now.ToString("o"),"baseline_update",Get(cs,"UpdateTime"));
        }
        var changes=Dict(p,"changes"); string[] allowed={"CSName","CSUnit","CSDescription","DataPoint","IsUse","MaxValue","MinValue","ALMH","ALML","ods"};
        foreach(var kv in changes) {if(!allowed.Contains(kv.Key)) throw new ArgumentException("Unknown channel field "+kv.Key); Set(cs,kv.Key,kv.Value);}
        if(Convert.ToDouble(Get(cs,"MaxValue"))<Convert.ToDouble(Get(cs,"MinValue")) || Convert.ToDouble(Get(cs,"ALMH"))<Convert.ToDouble(Get(cs,"ALML"))) throw new ArgumentException("Maximum/high alarm cannot be below minimum/low alarm");
        if((int)Get(cs,"DataPoint") < -1 || (int)Get(cs,"DataPoint")>8 || !new[]{0,1}.Contains((int)Get(cs,"IsUse"))) throw new ArgumentException("Invalid decimal count or enabled state");
        string b=Backup("channel-save"); UpdateTable("HardCS",(int)Get(cs,"ID"),changes); a.SetValue(cs,pi); Call(app,"ReloadPV"); CloseChildren(); return Obj("channel",Scalars(cs),"backup",b);
    }
    static object WriteStatus(Dictionary<string,object> p) {
        object h=Hard.GetValue(HardIndex(Int(p,"hardware_id"))); object cs=((Array)Get(h,"m_HardCS")).GetValue(ParamIndex(h,Int(p,"parameter_id")));
        double wanted=Convert.ToDouble(p["value"]); long baseline=Convert.ToInt64(p["baseline_update"]); bool fresh=(int)Get(h,"ErrorNum")<8 && Convert.ToInt64(Get(cs,"UpdateTime"))>baseline;
        string status=(int)Get(cs,"CSbWriteValue")!=0?"submitted":fresh && Math.Abs(Convert.ToDouble(Get(cs,"CSValue"))-wanted)<0.0001?"verified":"unknown";
        return Obj("status",status,"read_value",fresh?Get(cs,"CSValue"):null,"updated_at",Get(cs,"UpdateTime"),"pending",Get(cs,"CSbWriteValue"));
    }
    static Dictionary<string,object> Settings() { return settingsMap.ToDictionary(k=>k.Key,k=>Get(app,k.Value)); }
    static void SaveSettings(Dictionary<string,object> changes) {
        var proposed=Settings(); foreach(var kv in changes) {if(!settingsMap.ContainsKey(kv.Key)) throw new ArgumentException("Unknown setting "+kv.Key); proposed[kv.Key]=kv.Value;}
        if(Convert.ToInt32(proposed["record_seconds"])<1 || Convert.ToInt32(proposed["sample_seconds"])<0 || Convert.ToInt32(proposed["sample_seconds"])>60 || Convert.ToInt32(proposed["language"])<0 || Convert.ToInt32(proposed["language"])>2) throw new ArgumentException("Invalid interval or language");
        foreach(string key in new[]{"meter_width","meter_height","meter_big_width","font_size","name_font_size","chart_minutes","tag_count"}) if(Convert.ToDouble(proposed[key])<1 || Convert.ToDouble(proposed[key])>10000) throw new ArgumentException("Invalid "+key);
        if(Convert.ToDouble(proposed["minimum"])>Convert.ToDouble(proposed["maximum"])) throw new ArgumentException("minimum exceeds maximum");
        Backup("settings"); foreach(var kv in changes) Set(app,settingsMap[kv.Key],kv.Value); Call(app,"SetSystemInfo");
        if(thteReader!=null && changes.ContainsKey("sample_seconds"))thteReader.PollMilliseconds=Math.Max(1000,(int)Get(app,"AdTime")*1000);
        if(changes.ContainsKey("language")) Call(main,new[]{"SetCn","SetBg5","SetEn"}[(int)Get(app,"m_Language")]); CloseChildren();
    }
    static void UpdateTable(string table,int id,Dictionary<string,object> values) {
        using(var db=Connection(Path.Combine(dataDir,"Meters.bda"),false)) using(var cmd=db.CreateCommand()) {
            cmd.CommandText="UPDATE ["+table+"] SET "+String.Join(",",values.Keys.Select(k=>"["+k+"]=?"))+" WHERE ID=?";
            foreach(var v in values.Values) cmd.Parameters.AddWithValue("@p",v??DBNull.Value); cmd.Parameters.AddWithValue("@id",id); if(cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("Expected exactly one updated row");
        }
    }
    static void PersistAlarm() {var phones=(string[])Get(app,"m_PhoneNumber"); var values=new Dictionary<string,object>(); for(int i=0;i<5;i++)values["F"+(i+1)]=phones[i]; values["F6"]=Get(app,"m_AlarmComport"); UpdateTable("AlarmInfo",1,values);}
    static void CloseChildren() { foreach(var f in main.MdiChildren) f.Close(); }
    static Form OpenView(string name) {
        if(!viewTypes.ContainsKey(name)) throw new ArgumentException("Unknown view: "+name);
        string type=viewTypes[name]; var form=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.GetType().Name==type);
        if(form==null) {
            form=(Form)Activator.CreateInstance(asm.GetType("ThybMeterManager."+type,true));
            var references=new Dictionary<string,string>{{"WndList","pWndList"},{"TrendChart","pWndTrend"},{"ToolConfig","pWndToolConfig"},{"MainMeter","pWndMainMeter"},{"Tag","pWndTag"},{"Report","pWndReport"},{"HistoryChart","pWndChart"},{"RealBar","pWndBar"},{"WndSet","pWndSet"},{"Guide","pWndGuide"},{"AddHard","pAddHard"},{"ToolConfigSet","pWndToolConfigSet"}};
            if(references.ContainsKey(type))Set(app,references[type],form);
            if(type=="AlarmSet") {
                var smsForm=form;
                form.Load-=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),form,form.GetType().GetMethod("AlarmSet_Load",BF));
                form.Load+=delegate {var combo=(ComboBox)Get(smsForm,"ComPort");combo.Items.AddRange(SerialPort.GetPortNames());combo.Text=(string)Get(app,"m_AlarmComport");for(int n=0;n<5;n++)((TextBox)Get(smsForm,"textBox"+(n+1))).Text=((string[])Get(app,"m_PhoneNumber"))[n];};
            }
            PrepareHardwareForm(form,type);
            if(new[]{"WndList","TrendChart","ToolConfig","MainMeter","Tag","Report","HistoryChart","RealBar"}.Contains(type)) {form.MdiParent=main;form.WindowState=FormWindowState.Maximized;}
            form.Show();
        }
        form.Activate(); return form;
    }
    // Original Load handlers probe COM1..COM20. Merely inspecting configuration
    // should enumerate names, without toggling control lines or taking ports.
    static void PrepareHardwareForm(Form form,string type) {
        if(type!="WndList" && type!="AddHard")return;
        string handler=type=="WndList"?"WndList_Load":"AddHard_Load";
        form.Load-=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),form,form.GetType().GetMethod(handler,BF));
        form.Load+=delegate {
            Call(form,new[]{"SetCn","SetBig5","SetEn"}[(int)Get(app,"m_Language")]);
            var baud=(ComboBox)Get(form,"Baud");baud.Items.Clear();baud.Items.AddRange(new object[]{9600,4800});baud.Text="9600";
            var drivers=(ComboBox)Get(form,"DriverName");drivers.Items.Clear();
            if(type=="AddHard")drivers.SelectedIndexChanged+=(EventHandler)Delegate.CreateDelegate(typeof(EventHandler),form,form.GetType().GetMethod("SelectedIndexChanged",BF));
            foreach(object driver in (Array)Get(app,"m_DriverInfo"))if((int)Get(driver,"IsUse")==1){drivers.Items.Add(Get(driver,"DriverName"));drivers.Text=(string)Get(driver,"DriverName");}
            var ports=(ComboBox)Get(form,"ComPort");ports.Items.Clear();ports.Items.AddRange(SerialPort.GetPortNames());if(ports.Items.Count>0)ports.SelectedIndex=ports.Items.Count-1;
            var stop=(ComboBox)Get(form,"Stopbit");stop.Items.Clear();stop.Items.AddRange(new object[]{1,2});stop.Text="1";
            if(type=="WndList"){Call(form,"LoadParm");Call(form,"LoadHard");}else Call(form,"SelectedIndexChanged",null,EventArgs.Empty);
        };
    }
    static object ViewInfo(Form f) {return Obj("form",f.GetType().Name,"name",f.Name,"type",f.GetType().Name,"title",f.Text);}
    static object ViewAction(Dictionary<string,object> p) {
        string view=Str(p,"view"), action=Str(p,"action");
        if(action=="fullscreen") {Call(main,"HideToolBar");return Obj("fullscreen",!((Control)Get(main,"mToolBar")).Visible);}
        var f=OpenView(view); var actions=new Dictionary<string,string>{{"zoom_in","ZoomAdd_Click"},{"zoom_out","ZoomSub_Click"},{"refresh","ToolUpData_Click"},{"next","NextPage_Click"},{"previous","PrePage_Click"},{"first","Fpage_Click"},{"last","EndPage_Click"},{"play","Play_Click"},{"stop_play","Stop_Click"},{"list_edit","ToolUser_Click"},{"list_clear","ToolClear_Click"},{"list_default","ToolDefualt_Click"},{"list_save","ToolUpData_Click"}};
        if(action=="close") f.Close(); else if(action=="select") {var ids=((IEnumerable)p["channel_ids"]).Cast<object>().Select(Convert.ToInt32).ToArray(); var tree=Get(f,"TreeHardView") as TreeView; if(tree==null) throw new ArgumentException("View does not have a hardware selector"); int hi=HardIndex(Int(p,"hardware_id")); tree.SelectedNode=tree.Nodes.Cast<TreeNode>().First(n=>n.Name==hi.ToString()); var ct=Get(f,"TreeChannelView") as TreeView; foreach(TreeNode node in ct.Nodes) {int ci; if(Int32.TryParse(node.Name,out ci)) {object h=Hard.GetValue(hi); var channels=(Array)Get(h,"m_HardCS"); if(ci>=0 && ci<(int)Get(h,"ParmNums")) node.Checked=ids.Contains((int)Get(channels.GetValue(ci),"ID"));}} }
        else if(action=="line_color") {int i=Int(p,"channel_index"); if(i<0||i>=((int[])Get(app,"m_LineColor")).Length) throw new ArgumentOutOfRangeException("channel_index"); ((int[])Get(app,"m_LineColor"))[i]=Int(p,"argb"); Call(app,"SetSystemInfo"); Call(f,"SetChart");}
        else if(action=="query" && view=="history") {int hi=HardIndex(Int(p,"hardware_id"));var tree=(TreeView)Get(f,"TreeHardView");tree.SelectedNode=tree.Nodes.Cast<TreeNode>().First(n=>n.Name==hi.ToString());((DateTimePicker)Get(f,"dt1")).Value=(DateTime)ConvertValue(p["start"],typeof(DateTime));((DateTimePicker)Get(f,"dt2")).Value=(DateTime)ConvertValue(p["end"],typeof(DateTime));Call(f,"ButtonOk_Click",null,EventArgs.Empty);}
        else if(actions.ContainsKey(action)) {string method=actions[action]; if(view=="meters" && action=="zoom_in")method="toolStripButton1_Click"; if(view=="meters" && action=="zoom_out")method="toolStripButton2_Click"; Call(f,method,null,EventArgs.Empty);}
        else throw new ArgumentException("Unknown view action"); return ViewInfo(f);
    }
    static object Describe(Control c,string parent,int depth) {
        string path=parent.Length==0?(c is Form?c.GetType().Name:c.Name):parent+"/"+c.Name; var d=Obj("path",path,"type",c.GetType().Name,"text",c.Text,"enabled",c.Enabled,"visible",c.Visible,"bounds",new[]{c.Left,c.Top,c.Width,c.Height});
        if(c is CheckBox)d["checked"]=((CheckBox)c).Checked;
        if(c is ComboBox)d["items"]=((ComboBox)c).Items.Cast<object>().Select(x=>Convert.ToString(x)).ToArray();
        if(c is TabControl)d["selected_index"]=((TabControl)c).SelectedIndex;
        if(c is TreeView)d["nodes"]=((TreeView)c).Nodes.Cast<TreeNode>().Select(NodeInfo).ToArray();
        if(c is DataGridView) {var grid=(DataGridView)c;d["row_count"]=grid.Rows.Count; d["columns"]=grid.Columns.Cast<DataGridViewColumn>().Select(x=>Obj("name",x.Name,"header",x.HeaderText,"visible",x.Visible,"read_only",x.ReadOnly)).ToArray(); d["rows"]=grid.Rows.Cast<DataGridViewRow>().Take(100).Select(r=>r.Cells.Cast<DataGridViewCell>().Select(x=>x.Value is DateTime?((DateTime)x.Value).ToString("o"):x.Value).ToArray()).ToArray();}
        if(c is ToolStrip)d["items"]=((ToolStrip)c).Items.Cast<ToolStripItem>().Select(x=>ItemInfo(x,path)).ToArray();
        if(depth<12)d["children"]=c.Controls.Cast<Control>().Select(x=>Describe(x,path,depth+1)).ToArray(); return d;
    }
    static object NodeInfo(TreeNode n) {return Obj("key",n.Name,"text",n.Text,"checked",n.Checked,"children",n.Nodes.Cast<TreeNode>().Select(NodeInfo).ToArray());}
    static object ItemInfo(ToolStripItem i,string parent) { var d=Obj("path",parent+"/"+i.Name,"text",i.Text,"enabled",i.Enabled,"visible",i.Visible); var drop=i as ToolStripDropDownItem; if(drop!=null)d["items"]=drop.DropDownItems.Cast<ToolStripItem>().Select(x=>ItemInfo(x,parent+"/"+i.Name)).ToArray(); return d; }
    static Control FindControl(string path) {
        var parts=path.Split('/'); Control c=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.GetType().Name==parts[0]); if(c==null) throw new ArgumentException("Form is not open");
        for(int i=1;i<parts.Length;i++) { c=c.Controls.Cast<Control>().FirstOrDefault(x=>x.Name==parts[i]); if(c==null)throw new ArgumentException("Control path no longer exists");}return c;
    }
    static IEnumerable<KeyValuePair<string,ToolStripItem>> ToolItems(Control c,string parent) {string path=parent==""?(c is Form?c.GetType().Name:c.Name):parent+"/"+c.Name;if(c is ToolStrip)foreach(var pair in NestedItems(((ToolStrip)c).Items.Cast<ToolStripItem>(),path))yield return pair;foreach(Control child in c.Controls)foreach(var pair in ToolItems(child,path))yield return pair;}
    static IEnumerable<KeyValuePair<string,ToolStripItem>> NestedItems(IEnumerable<ToolStripItem> items,string parent){foreach(var item in items){string path=parent+"/"+item.Name;yield return new KeyValuePair<string,ToolStripItem>(path,item);var drop=item as ToolStripDropDownItem;if(drop!=null)foreach(var pair in NestedItems(drop.DropDownItems.Cast<ToolStripItem>(),path))yield return pair;}}
    static object UiAction(Dictionary<string,object> p) {
        string path=Str(p,"path"), action=Str(p,"action"); Control c;
        try{c=FindControl(path);}catch(ArgumentException){if(action!="invoke")throw;var item=Application.OpenForms.Cast<Form>().SelectMany(f=>ToolItems(f,"")).Where(pair=>pair.Key==path).Select(pair=>pair.Value).SingleOrDefault();if(item==null||!item.Enabled)throw new ArgumentException("Tool item does not exist or is disabled");if(item.Name=="ToolStart"||item.Name=="StartMenuItem")return Dispatch("acquisition",Obj("action","start"));if(item.Name=="ToolStop"||item.Name=="StopMenuItem")return Dispatch("acquisition",Obj("action","stop"));if(item.Name=="ClearHard")return Dispatch("hardware_clear",Obj());Backup("ui-invoke");item.PerformClick();return Obj("invoked",path);}
        if(sandbox && action=="invoke" && ((c.FindForm().GetType().Name=="AlarmSet" && c.Name=="button1") || c.Name=="CheckHardButton"))throw new InvalidOperationException("Serial/SMS actions disabled in sandbox");
        if(action=="invoke" && (c.Name=="DelButton" || (c.FindForm().GetType().Name=="ClearDataWnd" && c.Name=="CMDOK")))throw new InvalidOperationException("Use the stable-ID deletion tools; they automatically back up affected data");
        if(action=="invoke")Backup("ui-invoke");
        if(action=="invoke") { var button=c as Button; if(button==null)throw new ArgumentException("invoke requires a button; use semantic tools for menu operations"); if(!button.Enabled)throw new InvalidOperationException("Button is disabled");button.PerformClick(); }
        else if(action=="close") {var form=c as Form;if(form==null)throw new ArgumentException("close requires a form");if(form==main)return Dispatch("close",Obj());form.Close();}
        else if(action=="cell") {var g=c as DataGridView;if(g==null)throw new ArgumentException("cell requires DataGridView");int row=Int(p,"row"),col=Int(p,"column");if(g.Columns[col].ReadOnly||g.Rows[row].Cells[col].ReadOnly)throw new InvalidOperationException("Read-only cell"); if(g.FindForm().GetType().Name!="WndList")throw new InvalidOperationException("Editable cells only supported for the hardware grid");throw new InvalidOperationException("Use meter_channel_update or meter_parameter_write with stable IDs for parameter cells");}
        else if(action=="node") {var tree=c as TreeView;if(tree==null)throw new ArgumentException("node requires TreeView");var n=tree.Nodes.Find(Str(p,"key"),true).Single();if(p.ContainsKey("checked"))n.Checked=Bool(p,"checked");if(Bool(p,"selected",true))tree.SelectedNode=n;}
        else if(action=="set") {
            var values=Dict(p,"properties"); string[] allowed={"Text","Checked","SelectedIndex","Value","Width","Height","Left","Top","BackColor","ForeColor","SplitterDistance","Visible"};
            foreach(var kv in values) {if(!allowed.Contains(kv.Key))throw new ArgumentException("Property not allowed");if(c is RichTextBox && c==Get(main,"ComListInfo"))throw new InvalidOperationException("Serial log is read-only through MCP");var prop=c.GetType().GetProperty(kv.Key);if(prop==null||!prop.CanWrite)throw new ArgumentException("Property is not writable");prop.SetValue(c,ConvertValue(kv.Value,prop.PropertyType),null);}
        } else throw new ArgumentException("Unknown UI action"); return Describe(c,"",0);
    }
    static object Capture(Dictionary<string,object> p) {
        string path=Path.GetFullPath(Str(p,"path"));Directory.CreateDirectory(Path.GetDirectoryName(path));Control c=p.ContainsKey("control")?FindControl(Str(p,"control")):main;
        using(var bitmap=new Bitmap(Math.Max(1,c.Width),Math.Max(1,c.Height))) { c.DrawToBitmap(bitmap,new Rectangle(0,0,bitmap.Width,bitmap.Height)); bitmap.Save(path,ImageFormat.Png); }return Obj("path",path);
    }
    static object Print(Dictionary<string,object> p) {
        string printer=Str(p,"printer"); if(!PrinterSettings.InstalledPrinters.Cast<string>().Contains(printer))throw new ArgumentException("An installed printer must be explicitly specified");
        Control c=p.ContainsKey("control")?FindControl(Str(p,"control")):main;
        using(var bitmap=new Bitmap(c.Width,c.Height)) using(var doc=new PrintDocument()) {c.DrawToBitmap(bitmap,new Rectangle(0,0,c.Width,c.Height));doc.PrinterSettings.PrinterName=printer;doc.PrintController=new StandardPrintController();doc.PrintPage+=delegate(object s,PrintPageEventArgs e){e.Graphics.DrawImage(bitmap,e.MarginBounds);};doc.Print();}return Obj("submitted_to_spooler",true,"printer",printer);
    }
    static object SmsTest(Dictionary<string,object> p) {
        if(sandbox)throw new InvalidOperationException("SMS transmission is disabled in sandbox");string port=Str(p,"port"),phone=Str(p,"phone");
        if(!SerialPort.GetPortNames().Contains(port)||!System.Text.RegularExpressions.Regex.IsMatch(phone,"^\\+?[0-9]{5,20}$"))throw new ArgumentException("Explicit valid port and phone required");
        using(var serial=new SerialPort(port,115200,Parity.None,8,StopBits.One)) {serial.ReadTimeout=1000;serial.WriteTimeout=1000;serial.DtrEnable=true;serial.RtsEnable=true;serial.Open();foreach(string cmd in new[]{"AT","AT+CREG?","AT+CMGF=1"}) {serial.Write(cmd+"\r\n");string response=ReadModem(serial,"OK",2000);if(!response.Contains("OK"))throw new IOException("Modem command failed before SMS submission: "+response);}serial.Write("AT+CMGS=\""+phone+"\"\r\n");string prompt=ReadModem(serial,">",2000);if(!prompt.Contains(">"))throw new IOException("Modem did not accept SMS recipient: "+prompt);serial.Write("Test\r\n"+(char)26);string receipt=ReadModem(serial,"+CMGS",3000);return Obj("status",receipt.Contains("+CMGS")?"modem_accepted":"unknown","response",receipt,"note","Modem acceptance does not prove delivery");}
    }
    static string ReadModem(SerialPort serial,string token,int milliseconds) {var text=new StringBuilder();var until=DateTime.UtcNow.AddMilliseconds(milliseconds);while(DateTime.UtcNow<until){text.Append(serial.ReadExisting());if(text.ToString().Contains(token)||text.ToString().Contains("ERROR"))break;Thread.Sleep(20);}return text.ToString();}
    static void SetMobile(bool enabled) { if(sandbox && enabled)throw new InvalidOperationException("Mobile listener disabled in sandbox"); if(enabled && !mobile) {Call(main,"StartServer");var server=Get(typeofOriginalMain(),"m_server") as System.Net.Sockets.TcpListener;if(server==null||!server.Server.IsBound)throw new InvalidOperationException("Web listener could not bind port 8080");mobile=true;} else if(!enabled)StopMobile(); Set(app,"m_MeterBigHeight",enabled?1:0);((ToolStripMenuItem)Get(main,"StartApp")).Checked=enabled;Call(app,"SetSystemInfo"); }
    static Type typeofOriginalMain(){return asm.GetType("ThybMeterManager.MainFrame");}
    static void StopMobile(){try{var server=Get(typeofOriginalMain(),"m_server") as System.Net.Sockets.TcpListener;if(server!=null)server.Stop();}catch{}mobile=false;}
    static object Restore(Dictionary<string,object> p) {
        RequireStopped(); string source=Path.GetFullPath(Str(p,"backup"));if(!File.Exists(Path.Combine(source,"Meters.bda")))throw new ArgumentException("Backup lacks Meters.bda");string b=Backup("before-restore");CloseChildren();OleDbConnection.ReleaseObjectPool();foreach(string file in Directory.GetFiles(source,"*.bda"))File.Copy(file,Path.Combine(dataDir,Path.GetFileName(file)),true);Call(app,"InitDataBase");Call(app,"LoadAlarmInfo");return Obj("restored",source,"backup",b,"hardware",Hardware());
    }
    static object Replay(Dictionary<string,object> p) {
        if(!sandbox)throw new InvalidOperationException("Replay is only allowed in an explicitly marked sandbox");int hi=HardIndex(Int(p,"hardware_id"));object h=Hard.GetValue(hi);var a=(Array)Get(h,"m_HardCS");var vals=((IEnumerable)p["values"]).Cast<object>().ToArray();for(int i=0;i<Math.Min(vals.Length,(int)Get(h,"ParmNums"));i++){object cs=a.GetValue(i);Set(cs,"CSValue",vals[i]);Set(cs,"UpdateTime",DateTimeOffset.UtcNow.ToUnixSecondsCompat());a.SetValue(cs,i);}Set(h,"ErrorNum",Int(p,"error_count"));Hard.SetValue(h,hi);Set(app,"m_StartServer",1);if(Bool(p,"save"))Call(app,"AddRecord");return Channels(p);
    }
    static object Layout(Dictionary<string,object> p) {
        var pv=(Array)Get(app,"m_PV");if(p.ContainsKey("channels")){var selected=((IEnumerable)p["channels"]).Cast<Dictionary<string,object>>().ToArray();if(selected.Length>pv.Length)throw new ArgumentException("Too many channels");var seen=new HashSet<int>();var entries=new List<object>();foreach(var pair in selected){int hi=HardIndex(Int(pair,"hardware_id"));object h=Hard.GetValue(hi);int pi=ParamIndex(h,Int(pair,"parameter_id"));object cs=((Array)Get(h,"m_HardCS")).GetValue(pi);if((int)Get(cs,"RegType")!=0||!seen.Add((int)Get(cs,"ID")))throw new ArgumentException("Layout requires unique measurement parameters");object item=Activator.CreateInstance(pv.GetType().GetElementType());Set(item,"HardIndex",hi);Set(item,"CSIndex",pi);Set(item,"IsUse",1);entries.Add(item);}Backup("layout");for(int i=0;i<pv.Length;i++)pv.SetValue(i<entries.Count?entries[i]:Activator.CreateInstance(pv.GetType().GetElementType()),i);Set(app,"m_PVNums",entries.Count);Call(app,"SavePV");CloseChildren();}
        var result=new List<object>();for(int i=0;i<(int)Get(app,"m_PVNums");i++){object item=pv.GetValue(i);int hi=Convert.ToInt32(Get(item,"HardIndex")),pi=Convert.ToInt32(Get(item,"CSIndex"));if(Convert.ToInt32(Get(item,"IsUse"))!=1||hi<0||hi>=Hard.Length)continue;object h=Hard.GetValue(hi);if((int)Get(h,"IsUse")!=1||pi<0||pi>=(int)Get(h,"ParmNums"))continue;object cs=((Array)Get(h,"m_HardCS")).GetValue(pi);result.Add(Obj("position",result.Count,"hardware_id",Get(h,"ID"),"parameter_id",Get(cs,"ID"),"enabled",Get(item,"IsUse")));}return result;
    }
    static OleDbConnection Connection(string path,bool read) {var c=new OleDbConnection("Provider=Microsoft.Jet.OLEDB.4.0;Data Source="+path+";Mode="+(read?"Read":"Share Deny None")+";");c.Open();return c;}

    // Independent x86 worker: never changes original App.m_DBConn or UI state.
    static object Db(Dictionary<string,object> req) {
        string root=Path.GetFullPath(Str(req,"data_dir"));string action=Str(req,"action");long start=Convert.ToInt64(req.ContainsKey("start")?req["start"]:0);long end=Convert.ToInt64(req.ContainsKey("end")?req["end"]:Int32.MaxValue);
        if(start<0||end<start||end>Int32.MaxValue)throw new ArgumentException("Invalid legacy timestamp range");
        if(action=="tables") {using(var db=Connection(Path.Combine(root,"Meters.bda"),true))return db.GetSchema("Tables").Rows.Cast<DataRow>().Where(r=>Convert.ToString(r["TABLE_TYPE"])=="TABLE").Select(r=>r["TABLE_NAME"]).ToArray();}
        if(action=="fixture") {if(!File.Exists(Path.Combine(root,".meter-sandbox")))throw new InvalidOperationException("Fixture requires sandbox marker");foreach(Dictionary<string,object> row in (IEnumerable)req["rows"]) {long time=Convert.ToInt64(row["timestamp"]);string file=Path.Combine(root,"Record"+(time/86400)+".bda");if(!File.Exists(file))File.Copy(Path.Combine(root,"record.bda"),file);using(var db=Connection(file,false))using(var cmd=db.CreateCommand()){cmd.CommandText="INSERT INTO D1(DataTime,TH1) VALUES (?,?)";cmd.Parameters.AddWithValue("@time",time);cmd.Parameters.AddWithValue("@values",Str(row,"values"));cmd.ExecuteNonQuery();}}return Obj("seeded",true);}
        int slot=Int(req,"slot",1);if(slot<1||slot>150)throw new ArgumentException("Invalid hardware slot");int limit=Math.Max(1,Math.Min(Int(req,"limit",1000),100000));int afterDay=Int(req,"after_day",-1),afterId=Int(req,"after_id",0);var rows=new List<object>();var missing=new List<string>();object cursor=null;bool more=false;var affected=new List<object>();
        var files=Directory.GetFiles(root,"Record*.bda").Select(f=>new{Path=f,Day=ParseDay(f)}).Where(f=>f.Day>=0 && f.Day>=start/86400 && f.Day<=end/86400).OrderBy(f=>f.Day).ToArray();
        if(action!="delete")for(long day=start/86400;day<=end/86400 && day-start/86400<100000;day++)if(!files.Any(f=>f.Day==day))missing.Add("Record"+day+".bda");
        if(action=="delete" && !Bool(req,"dry_run",true) && !req.ContainsKey("backup_dir"))throw new ArgumentException("backup_dir required for deletion");
        foreach(var file in files) {
            if(action=="history" && file.Day<afterDay)continue;
            using(var db=Connection(file.Path,action!="delete" || Bool(req,"dry_run",true))) using(var cmd=db.CreateCommand()) {
                cmd.Parameters.AddWithValue("@start",start);cmd.Parameters.AddWithValue("@end",end);
                if(action=="delete") {
                    cmd.CommandText="SELECT COUNT(*) FROM D1 WHERE DataTime>=? AND DataTime<=?";int count=Convert.ToInt32(cmd.ExecuteScalar());
                    if(count>0 && !Bool(req,"dry_run",true)) {string backupDir=Path.GetFullPath(Str(req,"backup_dir"));Directory.CreateDirectory(backupDir);File.Copy(file.Path,Path.Combine(backupDir,Path.GetFileName(file.Path)),false);cmd.CommandText="DELETE FROM D1 WHERE DataTime>=? AND DataTime<=?";count=cmd.ExecuteNonQuery();}
                    affected.Add(Obj("file",Path.GetFileName(file.Path),"count",count));continue;
                }
                cmd.CommandText="SELECT TOP "+(limit+1)+" ID, DataTime, [TH"+slot+"] FROM D1 WHERE DataTime>=? AND DataTime<=?";
                if(file.Day==afterDay){cmd.CommandText+=" AND ID>?";cmd.Parameters.AddWithValue("@after",afterId);}cmd.CommandText+=" ORDER BY ID";
                using(var reader=cmd.ExecuteReader())while(reader.Read()) {
                    if(rows.Count>=limit){more=true;break;}int id=Convert.ToInt32(reader[0]);long time=Convert.ToInt64(reader[1]);string raw=reader.IsDBNull(2)?"":Convert.ToString(reader[2]);
                    object[] values=String.IsNullOrWhiteSpace(raw)?new object[0]:raw.Split('|').Select(s=>{double value;return Double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out value)&&!Double.IsNaN(value)&&!Double.IsInfinity(value)?(object)value:null;}).ToArray();
                    rows.Add(Obj("record_id",id,"timestamp",time,"time",new DateTimeOffset(1970,1,1,8,0,0,TimeSpan.FromHours(8)).AddSeconds(time).ToString("o"),"values",values,"quality",values.Length==0?"missing":"recorded","source",Path.GetFileName(file.Path)));cursor=Obj("day",file.Day,"id",id);
                }
                if(more)break;
            }
        }
        return action=="delete"?Obj("dry_run",Bool(req,"dry_run",true),"files",affected,"missing_files",missing):Obj("rows",rows,"next_cursor",more?cursor:null,"missing_files",missing);
    }
    static int ParseDay(string file){int n;return Int32.TryParse(Path.GetFileNameWithoutExtension(file).Substring(6),out n)?n:-1;}
    static long ToUnixSecondsCompat(this DateTimeOffset time){return (long)(time.ToUniversalTime()-new DateTimeOffset(1970,1,1,0,0,0,TimeSpan.Zero)).TotalSeconds;}
}
