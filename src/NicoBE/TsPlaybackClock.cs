namespace NicoBE;

// One instance per MPC-BE session. All state changes run on the dispatcher.
internal sealed class TsPlaybackClock(Action<double> corrected)
{
    RecordingInfo? recording;
    TsSeekMap? map;
    CancellationTokenSource? work;
    double duration,lastSeek,lastPosition,offset;
    bool unavailable;
    internal bool Resolving=>work!=null;
    internal Task Pending {get;private set;}=Task.CompletedTask;

    internal void Reset()
    {
        work?.Cancel();work=null;
        recording=null;map=null;unavailable=false;
        duration=lastSeek=lastPosition=offset=0;
    }
    internal void SetRecording(RecordingInfo value)
    {
        if(recording==value)return;
        recording=value;Invalidate();
    }
    internal void SetDuration(double value)
    {
        if(duration==value)return;
        duration=value;Invalidate();
    }
    void Invalidate()
    {
        map=null;unavailable=false;
        Schedule();
    }
    internal double Position(double raw)
    {
        // Also clear a previous correction when playback restarts without a seek notification.
        if(raw<1 && lastPosition>2 && lastSeek>0)Seek(0);
        lastPosition=raw;
        return raw+offset;
    }
    internal void Seek(double raw)
    {
        lastPosition=lastSeek=raw;
        Schedule();
    }
    void Schedule()
    {
        work?.Cancel();work=null;offset=0;
        if(lastSeek<=0 || unavailable || recording is not {} info
            || !TsSeekMap.Candidate(info,duration,DateTimeOffset.UtcNow))return;
        work=new();
        Pending=Resolve(info,duration,lastSeek,map,work);
    }
    async Task Resolve(RecordingInfo info,double reported,double seek,TsSeekMap? known,CancellationTokenSource request)
    {
        var token=request.Token;
        try
        {
            // Coalesce rapid progress-bar drag notifications before touching the file.
            await Task.Delay(50,token);
            var result=await Task.Run(()=>
            {
                var mapping=known??TsSeekMap.Create(info,reported,token);
                return (mapping,delta:mapping?.Offset(seek,token)??0);
            },token);
            if(work!=request || token.IsCancellationRequested)return;
            map=result.mapping;unavailable=map==null;
            offset=result.delta;
            if(offset!=0)TraceLog.Write($"ts-seek reported={reported:F3} seek={seek:F3} correction={offset:F3} corrected={lastPosition+offset:F3}");
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(work==request)TraceLog.Write("ts-seek unavailable: "+ex.Message);
        }
        finally
        {
            bool current=work==request;
            if(current)work=null;
            request.Dispose();
            // A failed verification releases the deferred seek at the original position.
            if(current)corrected(lastPosition+offset);
        }
    }
}
