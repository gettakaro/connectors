using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Tasks;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>Runs work on the game thread. Space Engineers's game state may only be touched there.</summary>
    public interface IMainThread
    {
        Task<T> Run<T>(Func<T> work);
    }

    /// <summary>Runs work inline. For tests and for code already on the game thread.</summary>
    public sealed class InlineThread : IMainThread
    {
        public Task<T> Run<T>(Func<T> work)
        {
            try { return Task.FromResult(work()); }
            catch (Exception e) { var t = new TaskCompletionSource<T>(); t.SetException(e); return t.Task; }
        }
    }

    /// <summary>
    /// A queue the game thread drains once per frame (TakaroBehaviour.Update) within a time budget, so a burst of
    /// Takaro requests never stalls a frame for long. Each item is small (read a list, send a message).
    /// </summary>
    public sealed class FrameQueue : IMainThread
    {
        readonly ConcurrentQueue<Action> _work = new ConcurrentQueue<Action>();
        readonly Stopwatch _sw = new Stopwatch();
        public double BudgetMs = 2.0;
        public int Pending { get { return _work.Count; } }

        public Task<T> Run<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Enqueue(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception e) { tcs.SetException(e); }
            });
            return tcs.Task;
        }

        /// <summary>Called from the game thread. Always runs at least one item so the queue cannot starve.</summary>
        public void Drain()
        {
            _sw.Restart();
            while (_work.TryDequeue(out Action a))
            {
                a();
                if (_sw.Elapsed.TotalMilliseconds >= BudgetMs) break;
            }
        }
    }
}
