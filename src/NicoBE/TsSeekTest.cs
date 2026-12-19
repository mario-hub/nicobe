using System.IO;
using System.Windows.Threading;

namespace NicoBE;

internal static class TsSeekTest
{
    // Synthetic packet headers only. The first half uses a lower byte rate,
    // so measuring only pre-wrap timestamps overestimates the total length.
    static void Fixture(string path)
    {
        using var file=File.Create(path);
        var p=new byte[188];
        for(int i=0;i<120000;i++)
        {
            Array.Fill(p,(byte)0xff);
            p[0]=0x47;p[1]=0x41;p[2]=0;p[3]=0x10;
            long time=((1L<<33)-660*90000L+Math.Min(i,60000)*990L+Math.Max(i-60000,0)*810L)&0x1ffffffffL;
            if(i==0)
            {
                p[2]=32;
                new byte[]{0,2,0xb0,23,0,1,0xc1,0,0,0xe1,0xff,0xf0,0,2,0xe1,0,0xf0,0,15,0xe1,16,0xf0,0,0,0,0,0}.CopyTo(p,4);
            }
            else if(i%5==0)
            {
                p[1]=1;p[2]=255;p[3]=0x20;p[4]=183;p[5]=16;
                p[6]=(byte)(time>>25);p[7]=(byte)(time>>17);p[8]=(byte)(time>>9);
                p[9]=(byte)(time>>1);p[10]=(byte)((time&1)<<7);
            }
            else
            {
                bool audio=i%2!=0;
                p[2]=(byte)(audio?16:0);
                p[4]=p[5]=0;p[6]=1;p[7]=(byte)(audio?0xc0:0xe0);p[11]=128;
                p[13]=(byte)(0x21|((time>>29)&14));p[14]=(byte)(time>>22);p[15]=(byte)((time>>14)|1);
                p[16]=(byte)(time>>7);p[17]=(byte)((time<<1)|1);
            }
            file.Write(p);
        }
    }
    internal static int Run()
    {
        if(ReleaseTestEnvironment.Root==null)throw new InvalidOperationException("Isolated release-test environment required.");
        var checks=new List<string>();
        void Check(bool value,string label){if(!value)throw new Exception(label);checks.Add(label);}
        var prior=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var path=Path.Combine(Paths.Root,"temp","seek.ts");
            var now=DateTimeOffset.UtcNow;
            var info=new RecordingInfo(path,1,1,511,now.AddDays(-1),now.AddDays(-1).AddSeconds(1225),0,TsSeekMap.Period-660);
            Check(!TsSeekMap.Candidate(info with{FirstPcrSeconds=300},1320,now),"Ordinary TS skips probing despite a duration discrepancy");
            Check(!TsSeekMap.Candidate(info,1200,now),"Accurate player duration skips probing even across the wrap");
            Check(!TsSeekMap.Candidate(info with{Start=now.AddSeconds(-1200),End=now.AddSeconds(25)},1320,now),"In-progress broadcast excluded");
            Check(!TsSeekMap.Candidate(info with{Path="a.mp4"},1320,now)&&!TsSeekMap.Candidate(info with{Path="a.mkv"},1320,now),"Containers excluded");
            Fixture(path);
            var token=CancellationToken.None;
            Check(TsSeekMap.Create(info,1320,token)==null,"Recent write excluded");
            File.SetLastWriteTimeUtc(path,now.UtcDateTime.AddDays(-1));
            Check(TsSeekMap.Create(info,1400,token)==null,"Unrelated duration mismatch excluded");
            var corrections=new List<double>();
            var clock=new TsPlaybackClock(corrections.Add);
            clock.SetDuration(1320);clock.Seek(990);clock.Position(992);clock.SetRecording(info);
            PlaybackLifecycleTest.Wait(clock.Pending);
            Check(corrections.Count==1 && Math.Abs(corrections[0]-933)<.1,"Late metadata applies offset to current position");
            Check(Math.Abs(clock.Position(1002)-corrections[0]-10)<.001,"No cumulative drift between seeks");
            clock.Seek(880);clock.Seek(990);PlaybackLifecycleTest.Wait(clock.Pending);
            Check(corrections.Count==2,"Superseded seeks cannot overwrite the last seek");
            clock.Seek(90);PlaybackLifecycleTest.Wait(clock.Pending);
            Check(clock.Position(95)==95 && corrections.Count==3 && corrections[^1]==90,"Pre-wrap seek restores unmodified time");
            clock.Seek(990);var pending=clock.Pending;clock.Reset();PlaybackLifecycleTest.Wait(pending);
            Check(clock.Position(992)==992&&corrections.Count==3,"File change cancels the old correction");
            clock.SetRecording(info);clock.SetDuration(1320);clock.Seek(990);PlaybackLifecycleTest.Wait(clock.Pending);
            Check(clock.Position(0)==0 && clock.Position(1)==1,"Restart from zero clears offset");
            File.SetLastWriteTimeUtc(path,now.UtcDateTime);
            clock.Seek(990);PlaybackLifecycleTest.Wait(clock.Pending);
            Check(!clock.Resolving&&corrections[^1]==990,"File modification releases deferred seek with no correction");
            Paths.WriteJson("ts-seek-test.json",new{passed=true,checks});return 0;
        }
        catch(Exception ex){Paths.WriteJson("ts-seek-test.json",new{passed=false,checks,error=ex.ToString()});return 1;}
        finally{SynchronizationContext.SetSynchronizationContext(prior);}
    }
}
