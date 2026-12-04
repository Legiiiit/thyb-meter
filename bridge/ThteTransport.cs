using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Threading;

internal static class ThteFrames
{
    public static ushort Crc(IEnumerable<byte> bytes) {
        ushort crc=0xffff;foreach(byte value in bytes) {crc^=value;for(int bit=0;bit<8;bit++)crc=(ushort)((crc&1)!=0?(crc>>1)^0xa001:crc>>1);}return crc;
    }
    public static byte[] Request(int address) {
        if(address<1 || address>247)throw new ArgumentOutOfRangeException("address");
        var bytes=new byte[]{(byte)address,4,0,0,0,8,0,0};ushort crc=Crc(bytes.Take(6));bytes[6]=(byte)crc;bytes[7]=(byte)(crc>>8);return bytes;
    }
    // Accept a complete, addressed and CRC-checked eight-channel response only.
    public static bool Extract(List<byte> buffer,int address,out byte[] frame,out string error,ref int crcErrors) {
        frame=null;error="";
        while(buffer.Count>=3) {
            if(buffer[0]!=address || (buffer[1]!=4 && buffer[1]!=0x84)) {buffer.RemoveAt(0);continue;}
            if(buffer[1]==4 && buffer[2]!=16) {buffer.RemoveAt(0);continue;}
            int length=buffer[1]==4?21:5;if(buffer.Count<length)return false;
            var candidate=buffer.Take(length).ToArray();ushort crc=Crc(candidate.Take(length-2));
            if(candidate[length-2]!=(byte)crc || candidate[length-1]!=(byte)(crc>>8)) {crcErrors++;buffer.RemoveAt(0);continue;}
            buffer.RemoveRange(0,length);
            if(candidate[1]==0x84)error="Modbus exception "+candidate[2];else frame=candidate;
            return true;
        }
        return false;
    }
}

// One serial handle and one read-only request in flight. Never opens/closes per
// sample, never calls GUI code on this thread, and never sends a write function.
internal sealed class ThteTransport : IDisposable
{
    public readonly SerialPort Port;
    readonly int address;
    readonly Action<byte[]> receive;
    readonly Action<string> failure;
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly object gate=new object();
    Thread worker;
    int disposed,requests,replies,timeouts,crcErrors,openCount;
    volatile int pollMilliseconds=1000;
    string lastError="",lastResponse="";
    DateTime lastSuccess,opened;
    public int PollMilliseconds {get{return pollMilliseconds;}set{pollMilliseconds=Math.Max(1000,value);}}
    public ThteTransport(string port,int baud,int dataBits,Parity parity,StopBits stopBits,int address,Action<byte[]> receive,Action<string> failure) {
        this.address=address;this.receive=receive;this.failure=failure;
        ThteFrames.Request(address); // Validate before touching hardware.
        Port=new SerialPort(port,baud,parity,dataBits,stopBits) {DtrEnable=true,RtsEnable=true,Handshake=Handshake.None,ReadTimeout=100,WriteTimeout=500};
    }
    public void Start() {if(worker!=null)throw new InvalidOperationException("Transport already started");worker=new Thread(Run){IsBackground=true,Name="THTE read-only serial"};worker.Start();}
    public Dictionary<string,object> Snapshot() {lock(gate)return new Dictionary<string,object> {{"mode","thte_persistent"},{"requests",requests},{"replies",replies},{"timeouts",timeouts},{"crc_errors",crcErrors},{"open_count",openCount},{"poll_ms",pollMilliseconds},{"opened_utc",opened==DateTime.MinValue?null:opened.ToString("o")},{"last_success_utc",lastSuccess==DateTime.MinValue?null:lastSuccess.ToString("o")},{"last_error",lastError},{"last_response",lastResponse}};}
    void Fault(string message) {lock(gate)lastError=message;if(!stop.WaitOne(0))failure(message);}
    void Run() {
        try {
            Port.Open();lock(gate){openCount++;opened=DateTime.UtcNow;}
            var request=ThteFrames.Request(address);
            while(!stop.WaitOne(0)) {
                var cycle=Stopwatch.StartNew();var buffer=new List<byte>();byte[] frame=null;string error="";int badCrc=0;
                Port.DiscardInBuffer();Port.Write(request,0,request.Length);lock(gate)requests++;
                while(!stop.WaitOne(10) && cycle.ElapsedMilliseconds<850) {
                    int available=Port.BytesToRead;
                    if(available==0)continue;
                    var bytes=new byte[Math.Min(available,256)];int count=Port.Read(bytes,0,bytes.Length);buffer.AddRange(bytes.Take(count));
                    if(ThteFrames.Extract(buffer,address,out frame,out error,ref badCrc))break;
                    if(buffer.Count>512)buffer.RemoveRange(0,buffer.Count-256);
                }
                if(stop.WaitOne(0))break;
                lock(gate)crcErrors+=badCrc;
                if(frame!=null) {
                    lock(gate){replies++;lastSuccess=DateTime.UtcNow;lastError="";lastResponse=BitConverter.ToString(frame);}
                    receive(frame);
                } else {lock(gate)timeouts++;Fault(error!=""?error:badCrc>0?"No valid response (CRC rejected)":"No response within 850 ms");}
                int wait=Math.Max(1,pollMilliseconds-(int)cycle.ElapsedMilliseconds);if(stop.WaitOne(wait))break;
            }
        } catch(Exception error) {if(!stop.WaitOne(0))Fault(error.GetType().Name+": "+error.Message);}
        finally {try{Port.Close();}catch{}}
    }
    public void Dispose() {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;stop.Set();try{Port.Close();}catch{}
        bool finished=worker==null || worker.Join(1500);try{Port.Dispose();}catch{}if(finished)stop.Dispose();
    }
}
