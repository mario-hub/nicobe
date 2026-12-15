using System.IO;
using System.Text.Json;

namespace NicoBE.Encoder;

internal static class EncoderTimelineTest
{
    internal static int Run()
    {
        if(ReleaseTestEnvironment.Root==null)throw new InvalidOperationException("Isolated release-test environment required.");
        var checks=new List<string>();
        void Check(bool value,string name){if(!value)throw new Exception(name);checks.Add(name);}
        string report=Path.Combine(EncoderPaths.Logs,"timeline-test.json");
        try
        {
            double period=EncoderJob.TsClockPeriodSeconds;
            Check(EncoderJob.CrossesTsClockWrap(period-286,8960)&&!EncoderJob.CrossesTsClockWrap(period-286,100)
                &&!EncoderJob.CrossesTsClockWrap(1300,8960),"Detection only selects recordings crossing the 33-bit clock boundary");
            var settings=new EncoderSettings{Backend="CPU",Passes=1};
            var ordinary=EncoderJob.Arguments(settings,"input.ts","out.mp4",8,new[]{9,19},null);
            Check(ordinary.Contains("-copyts")&&ordinary.Contains("-start_at_zero")&&!ordinary.Contains("-correct_ts_overflow"),"Normal input retains existing FFmpeg timestamp behavior");
            var wrapped=EncoderJob.Arguments(settings,"input.ts","out.mp4",8,new[]{9,19},null,dualMono:new Dictionary<int,bool>{{19,true}},normalizeWrap:true);
            Check(!wrapped.Contains("-copyts")&&!wrapped.Contains("-start_at_zero")&&wrapped.Count(a=>a=="-correct_ts_overflow")==2
                &&wrapped.Contains("0:9")&&wrapped.Contains("0:19")&&wrapped.Contains("1:19"),"Wrap correction applies to each decoder input while retaining all audio");

            using var input=JsonDocument.Parse("""
                [{"index":8,"start_time":"95157.98","duration":"8959.98"},
                 {"index":9,"start_time":"95157.54","duration":"8959.95"},
                 {"index":19,"start_time":"95157.46","duration":"8959.97"}]
                """);
            var tracks=input.RootElement.EnumerateArray().ToArray();
            double Validate(string json,JsonElement[]? audio=null,double? limit=null,Func<JsonElement,Task<double>>? scan=null)
            {
                using var output=JsonDocument.Parse(json);
                return EncoderJob.ValidateOutputTimeline(output.RootElement,tracks[0],audio??tracks[1..],
                    new Dictionary<int,bool>(),95157.46,8960.43,limit,scan).GetAwaiter().GetResult();
            }
            void Reject(string json,string expected,string label)
            {
                try{Validate(json);}
                catch(InvalidDataException error){Check(error.Message.Contains(expected),label);return;}
                throw new Exception(label);
            }
            const string good="""
                {"format":{"duration":"8960.50"},"streams":[
                 {"codec_type":"video","start_time":"0.53","duration":"8959.98"},
                 {"codec_type":"audio","start_time":"0.08","duration":"8959.95"},
                 {"codec_type":"audio","start_time":"0.00","duration":"8959.97"}]}
                """;
            Check(Validate(good)==8960.50,"Accept continuous MP4 with normal stream delays");
            int scans=0;
            Task<double> Scan(JsonElement track)
            {
                scans++;
                Check(track.GetProperty("index").GetInt32()==19,"Only the disputed source stream is scanned");
                return Task.FromResult(8869.96);
            }
            Validate(good,scan:Scan);
            Check(scans==0,"Normal audio requires no packet scan");
            string early=good.Replace("8959.97","8870.00");
            Check(Validate(early,scan:Scan)==8960.50 && scans==1,"Accept early ending audio confirmed by packet timestamps");
            foreach(double measured in new[]{8959.97,double.NaN,0})
            {
                try{Validate(early,scan:_=>Task.FromResult(measured));throw new Exception("Unconfirmed audio end was accepted");}
                catch(InvalidDataException ex){Check(ex.Message.Contains("音声トラック 2"),"Reject truncated or unverified audio: "+measured);}
            }
            Reject(good.Replace("8960.50","104404.16"),"尺","Reject excess container duration even with correct start");
            Reject(good.Replace("8959.98","294.66"),"映像の終了時刻","Reject truncated video even when the container duration looks normal");
            Reject(good.Replace("8959.95","294.66"),"音声トラック 1","Reject truncated main audio with correct video duration");
            Reject(good.Replace("8959.97","9010.00"),"音声トラック 2","Reject secondary audio outside the expected end");
            using var shortTrack=JsonDocument.Parse("""{"index":19,"start_time":"95157.46","duration":"295.5"}""");
            Check(Validate(good.Replace("8959.97","295.5"),new[]{tracks[1],shortTrack.RootElement})==8960.50,"Keep a secondary audio track intentionally shorter in the source");
            const string mkv="""
                {"format":{"duration":"3.0"},"streams":[
                 {"codec_type":"video","start_time":"0.53","tags":{"DURATION":"00:00:02.990000000"}},
                 {"codec_type":"audio","start_time":"0.08","tags":{"DURATION":"00:00:03.000000000"}},
                 {"codec_type":"audio","start_time":"0.00","tags":{"DURATION":"00:00:02.980000000"}}]}
                """;
            Check(Validate(mkv,limit:3)==3.0,"Validate Matroska end timestamps and respect a clipped test encode");
            Paths.WriteJson("timeline-test.json",new{passed=true,checks});return 0;
        }
        catch(Exception ex){File.WriteAllText(report,JsonSerializer.Serialize(new{passed=false,checks,error=ex.ToString()}));return 1;}
    }
}
