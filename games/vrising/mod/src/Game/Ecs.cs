using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Unity.Collections;
using Unity.Entities;

namespace TakaroVRising.Game
{
    /// <summary>
    /// Access to the server's ECS world. Every member here must run on the game's main thread (see MainThread):
    /// the socket thread never touches entities. Components are read and written raw through the type index, because
    /// interop generic component accessors are not reliable for game structs under IL2CPP.
    /// </summary>
    public static unsafe class Ecs
    {
        static World _server;

        public static World Server
        {
            get
            {
                if (_server != null && _server.IsCreated) return _server;
                _server = null;
                foreach (World w in World.s_AllWorlds)
                    if (w.Name == "Server") { _server = w; break; }
                return _server;
            }
        }

        public static bool Ready { get { World w = Server; return w != null && w.IsCreated; } }
        public static EntityManager EM { get { return Server.EntityManager; } }

        /// <summary>Resolving a component type through interop is slow (a lookup per call), so it is done once per T.</summary>
        static class Type<T>
        {
            public static readonly ComponentType ReadOnly = new ComponentType(Il2CppType.Of<T>(), ComponentType.AccessMode.ReadOnly);
            public static readonly TypeIndex Index = TypeManager.GetTypeIndex(Il2CppType.Of<T>());
        }

        public static TypeIndex Index<T>() { return Type<T>.Index; }

        public static bool Has<T>(Entity e)
        {
            return e != Entity.Null && EM.Exists(e) && EM.HasComponent(e, Type<T>.ReadOnly);
        }

        public static T Read<T>(Entity e) where T : unmanaged
        {
            void* p = EM.GetComponentDataRawRW(e, Index<T>());
            return *(T*)p;
        }

        public static bool TryRead<T>(Entity e, out T value) where T : unmanaged
        {
            if (!Has<T>(e)) { value = default; return false; }
            value = Read<T>(e);
            return true;
        }

        public static void Write<T>(Entity e, T value) where T : unmanaged
        {
            EM.SetComponentDataRaw(e, Index<T>(), &value, sizeof(T));
        }

        static readonly Dictionary<string, EntityQuery> Queries = new Dictionary<string, EntityQuery>();

        /// <summary>All entities carrying T (a cached query; IncludeDisabled is not set).</summary>
        public static List<Entity> All<T>()
        {
            string key = typeof(T).FullName;
            if (!Queries.TryGetValue(key, out EntityQuery q))
            {
                var types = new Il2CppStructArray<ComponentType>(1);
                types[0] = Type<T>.ReadOnly;
                q = EM.CreateEntityQuery(types);
                Queries[key] = q;
            }
            NativeArray<Entity> arr = q.ToEntityArray(Allocator.Temp);
            var list = new List<Entity>(arr.Length);
            try { for (int i = 0; i < arr.Length; i++) list.Add(arr[i]); }
            finally { arr.Dispose(); }
            return list;
        }

        public static T System<T>() where T : ComponentSystemBase
        {
            return Server.GetExistingSystemManaged<T>();
        }
    }

    /// <summary>
    /// Work for the game's main thread. Requests from the socket thread are queued here and run by Pump(), which a
    /// Harmony postfix on a per-frame server system calls, within a time budget so a burst never stalls a frame.
    /// </summary>
    public static class MainThread
    {
        static readonly ConcurrentQueue<Action> Work = new ConcurrentQueue<Action>();
        static readonly Stopwatch Clock = new Stopwatch();
        public static long Frames;
        /// <summary>Main-thread time each frame may spend on queued work (the rest waits for the next frame).</summary>
        public static double BudgetMs = 2.0;
        public static event Action Tick;

        public static Task<T> Run<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Work.Enqueue(() =>
            {
                try { tcs.SetResult(f()); }
                catch (Exception e) { tcs.SetException(e); }
            });
            return tcs.Task;
        }

        public static Task Run(Action f) { return Run<object>(() => { f(); return null; }); }

        /// <summary>Called once per frame on the main thread.</summary>
        public static void Pump()
        {
            Frames++;
            Clock.Restart();
            try { Tick?.Invoke(); } catch (Exception) { }
            while (Clock.Elapsed.TotalMilliseconds < BudgetMs && Work.TryDequeue(out Action a))
            {
                try { a(); } catch (Exception) { }
            }
        }
    }
}
