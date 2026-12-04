using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

internal static class ThteTransportHarness
{
    static int checks;
    static void Check(bool good,string message){if(!good)throw new Exception(message);checks++;}
    static byte[] WithCrc(byte[] data){ushort crc=ThteFrames.Crc(data);return data.Concat(new[]{(byte)crc,(byte)(crc>>8)}).ToArray();}
    public static int Main(string[] args) {
        var json=new JavaScriptSerializer();
        if(args.Length>0 && args[0]=="live") {
            using(var reader=new ThteTransport(args[1],9600,8,Parity.None,StopBits.One,1,
                receivedFrame=>{lock(json){Console.WriteLine(json.Serialize(new{kind="frame",time=DateTimeOffset.Now.ToString("o"),response=BitConverter.ToString(receivedFrame),values=Enumerable.Range(0,8).Select(i=>(short)((receivedFrame[3+2*i]<<8)|receivedFrame[4+2*i])/10.0).ToArray()}));Console.Out.Flush();}},
                faultMessage=>{lock(json){Console.WriteLine(json.Serialize(new{kind="error",time=DateTimeOffset.Now.ToString("o"),error=faultMessage}));Console.Out.Flush();}})) {
                reader.Start();Thread.Sleep(Int32.Parse(args[2])*1000);Console.WriteLine(json.Serialize(reader.Snapshot()));
            }
            return 0;
        }
        Check(BitConverter.ToString(ThteFrames.Request(1))=="01-04-00-00-00-08-F1-CC","original read request");
        bool rejected=false;try{ThteFrames.Request(0);}catch(ArgumentOutOfRangeException){rejected=true;}Check(rejected,"invalid address");
        var valid=WithCrc(new byte[]{1,4,16,0,43,0,44,0,37,0,43,0,39,0,144,0,41,0,42});
        var buffer=new List<byte>();int bad=0;byte[] frame;string error;
        for(int i=0;i<valid.Length-1;i++){buffer.Add(valid[i]);Check(!ThteFrames.Extract(buffer,1,out frame,out error,ref bad),"partial frame cannot become measurement");}
        buffer.Add(valid.Last());Check(ThteFrames.Extract(buffer,1,out frame,out error,ref bad) && frame.SequenceEqual(valid),"complete frame");
        var corrupt=(byte[])valid.Clone();corrupt[8]^=1;buffer.AddRange(corrupt);Check(!ThteFrames.Extract(buffer,1,out frame,out error,ref bad) && bad==1,"bad CRC rejected");
        buffer.AddRange(new byte[]{0xff,0,12});buffer.AddRange(valid);Check(ThteFrames.Extract(buffer,1,out frame,out error,ref bad) && frame.SequenceEqual(valid),"recover after noise/bad CRC");
        buffer.Clear();buffer.AddRange(WithCrc(new byte[]{2,4,16,0,43,0,44,0,37,0,43,0,39,0,144,0,41,0,42}));Check(!ThteFrames.Extract(buffer,1,out frame,out error,ref bad),"other address never accepted");
        buffer.Clear();buffer.AddRange(WithCrc(new byte[]{1,0x84,2}));Check(ThteFrames.Extract(buffer,1,out frame,out error,ref bad) && frame==null && error=="Modbus exception 2","exception never becomes data");
        Console.WriteLine(json.Serialize(new{passed=checks}));return 0;
    }
}
