using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

internal static class SerialReconnectHarness
{
    static int checks;
    static UsbSerialDevice D(string port,string vp="VID_1A86&PID_7523",string serial="") {return new UsbSerialDevice {port=port,instance_id=port,vendor_product=vp,unique_serial=serial!="",serial_number=serial};}
    static void Assert(bool valid,string name) {if(!valid)throw new Exception(name);checks++;}
    public static int Main(string[] args) {
        if(args.Length>0 && args[0]=="inventory") {Console.WriteLine(new JavaScriptSerializer().Serialize(UsbSerialInventory.Read()));return 0;}
        bool running=false,pending=false,busy=false,unhealthy=false;string port="COM8";int starts=0,stops=0,maps=0;
        var logs=new List<string>();var now=DateTime.UtcNow;
        var c=new SerialReconnect {Binding=new SerialBinding {enabled=true,hardware_id=1,vendor_product="VID_1A86&PID_7523",serial_number=""},IsRunning=()=>running,HasPendingWrite=()=>pending,ConfiguredPort=()=>port,IsUnhealthy=()=>unhealthy,Stop=()=>{running=false;stops++;},Start=()=>{if(busy)throw new Exception("port busy");running=true;starts++;},Remap=p=>{port=p;maps++;},Log=logs.Add};
        c.Tick(new[]{D("COM8")},now);Assert(starts==0 && c.State=="ready","enumeration must not start acquisition");
        c.RequestStart();c.Tick(new[]{D("COM8")},now);Assert(running && starts==1,"explicit start");
        c.Tick(new UsbSerialDevice[0],now.AddSeconds(2));Assert(!running && c.Wanted && c.State=="device_missing","unplug pauses and keeps request");
        c.Tick(new[]{D("COM3","BLUETOOTH")},now.AddSeconds(4));Assert(!running && maps==0,"Bluetooth never matched");
        c.Tick(new[]{D("COM11")},now.AddSeconds(12));Assert(running && port=="COM11" && maps==1 && starts==2,"replug at new COM resumes");
        c.Tick(new[]{D("COM11"),D("COM12")},now.AddSeconds(14));Assert(!running && c.State=="ambiguous","identical adapters never guessed");
        c.RequestStop();c.Tick(new[]{D("COM11")},now.AddSeconds(24));Assert(!running && !c.Wanted && starts==2,"manual stop cancels suspended resume");
        c.Tick(new[]{D("COM8")},now.AddSeconds(26));Assert(port=="COM8" && !running,"stopped startup remaps but stays stopped");
        busy=true;c.RequestStart();c.Tick(new[]{D("COM8")},now.AddSeconds(28));Assert(!running && c.Wanted && c.State=="retry_wait","occupied port not successful");
        busy=false;c.Tick(new[]{D("COM8")},now.AddSeconds(30));Assert(!running && starts==2,"backoff before retry");
        c.Tick(new[]{D("COM8")},now.AddSeconds(40));Assert(running && starts==3,"released port resumes after backoff");
        unhealthy=true;c.Tick(new[]{D("COM8")},now.AddSeconds(52));Assert(running && starts==4,"stale same-COM handle reopened");unhealthy=false;
        c.InventoryFailed(new Exception("enumeration failed"));Assert(!running && c.State=="inventory_error" && c.Wanted,"inventory failure suspends");
        c.Tick(new[]{D("COM8")},now.AddSeconds(64));Assert(running,"inventory recovery resumes");
        pending=true;c.Tick(new UsbSerialDevice[0],now.AddSeconds(66));Assert(!running && c.WriteBlocked && !c.Wanted,"pending write blocks resume");
        c.Tick(new[]{D("COM8")},now.AddSeconds(80));Assert(!running && c.State=="write_outcome_unknown","unknown write never resent");
        bool rejected=false;try {c.RequestStart();} catch(InvalidOperationException) {rejected=true;}Assert(rejected,"explicit restart must not hide unknown write");
        var b=new SerialBinding {enabled=true,vendor_product="VID_1A86&PID_7523",serial_number="unique-1"};string reason;
        Assert(SerialReconnect.Resolve(b,new[]{D("COM9",serial:"unique-1"),D("COM10",serial:"unique-2")},out reason).port=="COM9","unique serial distinguishes adapters");
        Assert(SerialReconnect.Resolve(b,new[]{D("COM9")},out reason)==null,"serial-bound device cannot fall back to generic match");
        var roundtrip=new JavaScriptSerializer().Deserialize<SerialBinding>(new JavaScriptSerializer().Serialize(b));Assert(roundtrip.serial_number==b.serial_number,"binding JSON roundtrip");
        Console.WriteLine(new JavaScriptSerializer().Serialize(new {passed=checks,starts=starts,stops=stops,maps=maps,logs=logs}));return 0;
    }
}
