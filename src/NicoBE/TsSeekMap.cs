using System.IO;

namespace NicoBE;

// MPC-BE's MPEG splitter can fall back to seeking by byte rate after the 33-bit
// PTS wraps. Only trust that mapping when we can reproduce the reported duration.
internal sealed class TsSeekMap
{
    internal const double Period=8589934592d/90000;
    const int Packet=188,Sample=512*1024,Head=10*1024*1024;
    readonly RecordingInfo info;
    readonly long length,rate,origin;
    readonly int video;
    readonly DateTime lastWrite;

    TsSeekMap(RecordingInfo info,long length,long rate,long origin,int video,DateTime lastWrite)
    {
        this.info=info;this.length=length;this.rate=rate;this.origin=origin;this.video=video;this.lastWrite=lastWrite;
    }

    // TsReader.End includes a 30 s margin after the final broadcast clock.
    // An ordinary recording never reaches the file-opening code below.
    internal static bool Candidate(RecordingInfo r,double duration,DateTimeOffset now)
    {
        double lastClock=(r.End-r.Start).TotalSeconds-30;
        return Path.GetExtension(r.Path).Equals(".ts",StringComparison.OrdinalIgnoreCase)
            && duration>0 && double.IsFinite(duration) && lastClock>0 && lastClock<Period-30
            && r.FirstPcrSeconds+lastClock>=Period && r.End<now
            && (duration<lastClock-5 || duration>lastClock+35);
    }

    static FileStream Open(string path)=>new(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1,FileOptions.RandomAccess);
    static int Read(FileStream file,byte[] buffer,long position,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        file.Position=position;
        int size=(int)Math.Min(buffer.Length,file.Length-position);
        file.ReadExactly(buffer.AsSpan(0,size));
        return size;
    }
    static int Payload(ReadOnlySpan<byte> p)
    {
        if(p[0]!=0x47 || (p[1]&0xc0)!=0x40 || (p[3]&0xd0)!=0x10)return Packet;
        return (p[3]&32)==0?4:5+p[4];
    }
    static int Pid(ReadOnlySpan<byte> p)=>((p[0]&31)<<8)|p[1];
    static long Pts(ReadOnlySpan<byte> p)
    {
        int j=Payload(p);
        if(j+14>Packet || p[j]!=0 || p[j+1]!=0 || p[j+2]!=1 || (p[j+7]&128)==0)return -1;
        j+=9;
        return ((long)(p[j]&14)<<29)|((long)p[j+1]<<22)|((long)(p[j+2]&254)<<14)|((long)p[j+3]<<7)|(uint)(p[j+4]>>1);
    }
    static long Pcr(ReadOnlySpan<byte> p)
    {
        if(p[0]!=0x47 || (p[1]&128)!=0 || (p[3]&32)==0 || p[4]<7 || (p[5]&16)==0)return -1;
        return ((long)p[6]<<25)|((long)p[7]<<17)|((long)p[8]<<9)|((long)p[9]<<1)|(uint)(p[10]>>7);
    }

    // Match the selected service, never a one-seg video or an unrelated program.
    static (int Video,int Audio) Streams(RecordingInfo info,ReadOnlySpan<byte> data)
    {
        int video=-1,audio=-1,pmt=-1;
        var section=new TsReader.Section();
        for(int i=0;i+Packet<=data.Length;i+=Packet)
        {
            var p=data.Slice(i,Packet);
            int pid=Pid(p[1..]);
            if(pmt<0)
            {
                int j=Payload(p);
                if(j>=Packet)continue;
                j+=1+p[j];
                if(j+12>Packet || p[j]!=2 || (p[j+3]<<8|p[j+4])!=info.ServiceId || Pid(p[(j+8)..])!=info.PcrPid)continue;
                pmt=pid;
            }
            if(pid!=pmt || (p[3]&16)==0)continue;
            int offset=(p[3]&32)==0?4:5+p[4];
            if(offset>=Packet)continue;
            section.Feed(p[offset..],(p[1]&64)!=0,p[3]&15,s=>
            {
                if(s.Length<16||s[0]!=2||(s[3]<<8|s[4])!=info.ServiceId)return;
                for(int k=12+((s[10]&15)<<8)+s[11];k+5<=s.Length-4;k+=5+((s[k+3]&15)<<8)+s[k+4])
                {
                    if(video<0 && s[k] is 1 or 2 or 0x1b or 0x24)video=Pid(s.AsSpan(k+1));
                    if(audio<0 && s[k] is 3 or 4 or 0x0f or 0x11)audio=Pid(s.AsSpan(k+1));
                }
            });
            if(video>=0 && audio>=0)break;
        }
        return (video,audio);
    }

    internal static TsSeekMap? Create(RecordingInfo info,double duration,CancellationToken token)
    {
        if(!Candidate(info,duration,DateTimeOffset.UtcNow))return null;
        var source=new FileInfo(info.Path);
        if(source.LastWriteTimeUtc>DateTime.UtcNow.AddSeconds(-30))return null;
        using var file=Open(info.Path);
        long length=file.Length;
        if(length<Head+20L*Sample || length%Packet!=0)return null;
        var buffer=new byte[Sample+Packet];
        Read(file,buffer,0,token);
        if(TsReader.FindPackets(buffer)!=(Packet,0))return null;
        var (video,audio)=Streams(info,buffer);
        if(video<0 || audio<0)return null;

        // Verify the wrap and recording length independently of the player's clock.
        long tail=length-Sample/Packet*Packet,last=-1;
        int size=Read(file,buffer,tail,token);
        for(int i=size-Packet;i>=0;i-=Packet)
        {
            var p=buffer.AsSpan(i,Packet);
            if(Pid(p[1..])==info.PcrPid && (last=Pcr(p))>=0)break;
        }
        double first=info.FirstPcrSeconds;
        double seconds=Period+last/90000d-first;
        if(last<0 || last/90000d>=first || Math.Abs(seconds-(info.End-info.Start).TotalSeconds+30)>30
            || Math.Abs(seconds-duration)<5)return null;

        // Reproduce the splitter's sparse initial bitrate estimate. A corrected
        // splitter, different sampling policy or ambiguous stream must opt out.
        long min=long.MaxValue,max=-1,lo=0,hi=0;
        long step=(length-Head)/20;
        for(int n=0;n<=20;n++)
        {
            long end=Head+n*step,start=n==0?0:end-Sample;
            start=(start+Packet-1)/Packet*Packet;
            while(start<end)
            {
                int count=Read(file,buffer,start,token);
                if(count<Packet)return null;
                int i=0;
                for(;i+Packet<=count && start+i<end;i+=Packet)
                {
                    var p=buffer.AsSpan(i,Packet);
                    int pid=Pid(p[1..]);
                    if(pid!=video && pid!=audio)continue;
                    long pts=Pts(p);
                    if(pts<0)continue;
                    if(n==0 && pts<min){min=pts;lo=start+i;}
                    if(pts>max){max=pts;hi=start+i;}
                }
                start+=i;
            }
        }
        if(hi<=lo || max<=min || Math.Abs(min/90000d-first)>2 || file.Length!=length)return null;
        long rate=(long)((hi-lo)*90000d/(max-min));
        if(rate<=0 || Math.Abs(length/(double)rate-duration)>1)return null;
        return new(info,length,rate,min,video,source.LastWriteTimeUtc);
    }

    internal double Offset(double seek,CancellationToken token)
    {
        if(!double.IsFinite(seek)||seek<=0 || seek*rate>=length)return 0;
        using var file=Open(info.Path);
        if(file.Length!=length || File.GetLastWriteTimeUtc(info.Path)!=lastWrite)return 0;
        long start=((long)(seek*rate)+Packet-1)/Packet*Packet;
        var buffer=new byte[Sample];
        int size=Read(file,buffer,start,token);
        long pts=-1,pcr=-1;
        for(int i=0;i+Packet<=size;i+=Packet)
        {
            var p=buffer.AsSpan(i,Packet);
            int pid=Pid(p[1..]);
            if(pid==video && pts<0)pts=Pts(p);
            if(pid==info.PcrPid && pcr<0)pcr=Pcr(p);
            if(pts>=0 && pcr>=0)break;
        }
        if(pts<0 || pts>=origin || pcr<0 || Math.Abs(pts-pcr)>2*90000 || file.Length!=length)return 0;
        // In the byte-seek fallback the first video PTS precedes the requested
        // position by one second. Between seeks keep a constant offset.
        double offset=TsReader.PcrDelta(pts,origin)/90000d+1-seek;
        return Math.Abs(offset)>3?offset:0;
    }
}
