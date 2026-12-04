using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

// Present-device enumeration, including CH340 devices omitted by Win32_SerialPort.
internal sealed class UsbSerialDevice
{
    public string port, instance_id, vendor_product, serial_number, name;
    public bool unique_serial;
}

internal static class UsbSerialInventory
{
    [StructLayout(LayoutKind.Sequential)] struct DeviceInfo { public uint size; public Guid classGuid; public uint devInst; public IntPtr reserved; }
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError=true)] static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DeviceInfo info, StringBuilder value, uint size, out uint required);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref DeviceInfo info, uint property, out uint type, byte[] value, uint size, out uint required);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    static byte[] Property(IntPtr set, ref DeviceInfo info, uint property) {
        uint type, required; var bytes=new byte[4096];
        return SetupDiGetDeviceRegistryProperty(set,ref info,property,out type,bytes,(uint)bytes.Length,out required)?bytes.Take((int)required).ToArray():new byte[0];
    }
    public static UsbSerialDevice[] Read() {
        var portsClass=new Guid("4D36E978-E325-11CE-BFC1-08002BE10318");
        var set=SetupDiGetClassDevs(ref portsClass,null,IntPtr.Zero,2); // DIGCF_PRESENT
        if(set==new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var result=new List<UsbSerialDevice>();
        try {
            for(uint i=0;;i++) {
                var info=new DeviceInfo {size=(uint)Marshal.SizeOf(typeof(DeviceInfo))};
                if(!SetupDiEnumDeviceInfo(set,i,ref info)) {int error=Marshal.GetLastWin32Error();if(error==259) break;throw new Win32Exception(error);}
                uint required; var buffer=new StringBuilder(4096);
                if(!SetupDiGetDeviceInstanceId(set,ref info,buffer,4096,out required)) throw new Win32Exception(Marshal.GetLastWin32Error());
                string instance=buffer.ToString();
                var match=Regex.Match(instance,@"^USB\\(VID_[0-9A-F]{4}&PID_[0-9A-F]{4})",RegexOptions.IgnoreCase);
                if(!match.Success) continue; // Bluetooth and unrelated ports are never candidates.
                string port;
                using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\"+instance+@"\Device Parameters")) port=key==null?null:Convert.ToString(key.GetValue("PortName"));
                if(port==null || !Regex.IsMatch(port,@"^COM[1-9][0-9]*$",RegexOptions.IgnoreCase)) continue;
                var capability=Property(set,ref info,15); // SPDRP_CAPABILITIES / CM_DEVCAP_UNIQUEID
                bool unique=capability.Length>=4 && (BitConverter.ToUInt32(capability,0)&0x10)!=0;
                result.Add(new UsbSerialDevice {port=port.ToUpperInvariant(),instance_id=instance,vendor_product=match.Groups[1].Value.ToUpperInvariant(),unique_serial=unique,serial_number=unique?instance.Substring(instance.LastIndexOf('\\')+1):"",name=Encoding.Unicode.GetString(Property(set,ref info,12)).TrimEnd('\0')});
            }
        } finally {SetupDiDestroyDeviceInfoList(set);}
        return result.ToArray();
    }
}

internal sealed class SerialBinding
{
    public bool enabled;
    public int hardware_id;
    public string vendor_product, serial_number, bound_instance_id;
}

// This controller contains no Windows calls; fake inventories exercise the same
// stop/remap/resume policy used by the real host, without touching any COM port.
internal sealed class SerialReconnect
{
    public SerialBinding Binding;
    public bool Wanted, WriteBlocked;
    public string State="disabled", Error="", ResolvedPort="";
    public DateTime LastChecked, NextAttempt;
    public Func<bool> IsRunning, HasPendingWrite, IsUnhealthy;
    public Func<string> ConfiguredPort;
    public Action Stop, Start;
    public Action<string> Remap, Log;

    public static UsbSerialDevice Resolve(SerialBinding binding, UsbSerialDevice[] devices, out string state) {
        var candidates=devices.Where(d=>String.Equals(d.vendor_product,binding.vendor_product,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(!String.IsNullOrEmpty(binding.serial_number)) candidates=candidates.Where(d=>d.unique_serial && String.Equals(d.serial_number,binding.serial_number,StringComparison.OrdinalIgnoreCase)).ToArray();
        state=candidates.Length==0?"device_missing":candidates.Length>1?"ambiguous":"matched";
        return candidates.Length==1?candidates[0]:null;
    }
    public void RequestStart() {
        if(Wanted && IsRunning())return;
        if(WriteBlocked || HasPendingWrite()) throw new InvalidOperationException("A device write has an unknown/pending outcome; resolve it before restarting acquisition");
        Wanted=true; NextAttempt=DateTime.MinValue;
    }
    public void RequestStop() {Wanted=false;Stop();SetState("stopped","");}
    void SetState(string state,string error) {if(State!=state || Error!=error) Log("USB auto-connect "+state+(error==""?"":": "+error));State=state;Error=error;}
    void Pause() {
        if(!IsRunning()) return;
        if(HasPendingWrite()) {WriteBlocked=true;Wanted=false;}
        Stop();
    }
    public void InventoryFailed(Exception error) {Pause();SetState(WriteBlocked?"write_outcome_unknown":"inventory_error",error.Message);}
    public void Tick(UsbSerialDevice[] devices,DateTime now) {
        LastChecked=now;
        if(Binding==null || !Binding.enabled) {SetState("disabled","");return;}
        string resolution; var device=Resolve(Binding,devices,out resolution);
        ResolvedPort=device==null?"":device.port;
        if(device==null) {Pause();SetState(WriteBlocked?"write_outcome_unknown":resolution,"");return;}
        if(WriteBlocked) {SetState("write_outcome_unknown","Automatic resume disabled after an interrupted device write");return;}
        if(State=="retry_wait" && now<NextAttempt) return;
        bool changed=!String.Equals(ConfiguredPort(),device.port,StringComparison.OrdinalIgnoreCase);
        if(IsRunning() && (changed || (now>=NextAttempt && IsUnhealthy()))) {Pause();if(WriteBlocked) {SetState("write_outcome_unknown","");return;}}
        try {
            if(changed) {Remap(device.port);Log("USB auto-connect saved port "+device.port);}
            if(Wanted && !IsRunning() && now>=NextAttempt) {
                if(HasPendingWrite()) {WriteBlocked=true;Wanted=false;SetState("write_outcome_unknown","");return;}
                NextAttempt=now.AddSeconds(10); Start();
            }
            SetState(IsRunning()?(IsUnhealthy()?"connecting":"monitoring"):Wanted?"retry_wait":"ready","");
        } catch(Exception error) {
            Pause(); NextAttempt=now.AddSeconds(10); SetState("retry_wait",error.Message);
        }
    }
}
