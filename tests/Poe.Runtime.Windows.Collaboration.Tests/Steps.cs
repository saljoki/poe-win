namespace Poe.Rooms.BoundaryFixture;

// Runs one conversation a step at a time, as a context of its own. So a test knows when the host only waits for its client, however slowly
// its threads run, and can place a stop on either side of that.
internal sealed class Steps : SynchronizationContext
{
    readonly Lock gate=new();
    readonly Queue<(SendOrPostCallback Step,object? State)> due=new();
    readonly List<(int Taken,TaskCompletionSource Reached)> waiting=[];
    bool running;
    // The steps that have ended.
    internal int Taken {get{lock(gate)return taken;}}
    int taken;
    // Runs before every step.
    internal Action? Before {get;init;}

    // No step is running or due, and at least so many have been taken.
    internal Task Idle(int after=1)
    {
        lock(gate)
        {
            if(!running && taken>=after)return Task.CompletedTask;
            var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((after,reached));
            return reached.Task;
        }
    }

    internal Task<T> Run<T>(Func<Task<T>> conversation)
    {
        var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _=>{try{done.SetResult(await conversation());}catch(Exception e){done.SetException(e);}},null);
        return done.Task;
    }

    public override void Post(SendOrPostCallback step,object? state)
    {
        lock(gate)
        {
            due.Enqueue((step,state));
            if(running)return;
            running=true;
        }
        ThreadPool.UnsafeQueueUserWorkItem(_=>Work(),null);
    }

    void Work()
    {
        var before=Current;
        SetSynchronizationContext(this);
        try
        {
            while(true)
            {
                (SendOrPostCallback Step,object? State) next;
                lock(gate)
                    if(!due.TryDequeue(out next))
                    {
                        running=false;
                        foreach(var (_,reached) in waiting.Where(w=>taken>=w.Taken))reached.SetResult();
                        waiting.RemoveAll(w=>taken>=w.Taken);
                        return;
                    }
                Before?.Invoke();
                next.Step(next.State);
                lock(gate)taken++;
            }
        }
        finally {SetSynchronizationContext(before);}
    }
}
