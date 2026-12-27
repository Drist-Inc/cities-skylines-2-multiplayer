using System;
using System.Diagnostics;
using Colossal;
using CS2M.API.Networking;
using CS2M.Networking;
using Game;
using Game.Rendering;
using Game.SceneFlow;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Injections
{
    internal static class ClientLodRamp
    {
        // The game raises frameLod by 1% per rendered frame, even when there are
        // no meshes left to load. Aim for the normal 30 FPS ramp on slow clients.
        internal static float Next(float previous, float current, float target, int remaining,
            double previousSeconds, double seconds)
        {
            double interval = Math.Min(previousSeconds, seconds);
            // Streaming the next detail level normally keeps a handful of meshes queued.
            // Throttle new requests if the queue grows. The game still waits for every mesh.
            if (remaining < 0 || remaining > 48 || !(interval >= .04 && previous > 0 && current < target &&
                target < float.MaxValue && current > previous)) return current;

            // A reset, a changed ramp in another game version or another mod
            // owns this frame. Only extend a normal step, capped at 5% total.
            float step = target * .01f;
            if (Math.Abs(current - previous - step) > step * .001f) return current;
            double limit = remaining > 24 ? 2 : 5;
            return Math.Min(target, previous + step * (float)Math.Min(limit, 30 * interval));
        }
    }

    [HarmonyPatch(typeof(RenderingSystem), nameof(RenderingSystem.PrepareRendering))]
    internal sealed class ClientMapLoading : IDisposable
    {
        private static ClientMapLoading _active;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Action<RenderingSystem, float> _setFrameLod;
        private int _lastFrame = -1;
        private int _frames, _advanced;
        private double _lastTime, _interval, _nextReport;
        private float _lastLod;

        private ClientMapLoading()
        {
            try
            {
                var setter = AccessTools.PropertySetter(typeof(RenderingSystem), nameof(RenderingSystem.frameLod));
                _setFrameLod = (Action<RenderingSystem, float>)Delegate.CreateDelegate(
                    typeof(Action<RenderingSystem, float>), setter);
            }
            catch (Exception ex)
            {
                Log.Warn($"[MapLoad] Default LOD ramp, setter unavailable ({ex.GetType().Name}).");
            }
        }

        internal static IDisposable Begin() => _active = new ClientMapLoading();
        internal static ClientMapLoading Active => _active;
        internal long ElapsedMs => _clock.ElapsedMilliseconds;
        internal LoadingScreenHold ScreenHold;

        public void Dispose()
        {
            if (_active != this) return;
            _active = null;
            Log.Info($"[MapLoad] Game load ended after {_clock.ElapsedMilliseconds}ms, " +
                     $"render frames={_frames}, accelerated={_advanced}.");
        }

        private static void Postfix(RenderingSystem __instance)
        {
            if (_active == null) return;
            try
            {
                var player = NetworkInterface.Instance.LocalPlayer;
                if (player.PlayerType != PlayerType.CLIENT || player.PlayerStatus != PlayerStatus.LOADING_MAP ||
                    !GameManager.instance.isGameLoading || GameManager.instance.gameMode != GameMode.Game ||
                    __instance.World != World.DefaultGameObjectInjectionWorld) return;
                _active.OnFrame(__instance);
            }
            catch (Exception ex)
            {
                _active = null;
                Log.Warn($"[MapLoad] Continuing with the default LOD ramp ({ex.GetType().Name}).");
            }
        }

        private void OnFrame(RenderingSystem renderer)
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _lastFrame) return;
            double now = _clock.Elapsed.TotalSeconds;
            double seconds = frame == _lastFrame + 1 && _frames != 0 ? now - _lastTime : 0;
            _lastFrame = frame;
            _lastTime = now;
            _frames++;

            var tasks = TaskManager.instance;
            float lod = renderer.frameLod;
            float target = renderer.levelOfDetail;
            int remaining = renderer.World.GetExistingSystemManaged<BatchMeshSystem>()?.loadingRemaining ?? -1;
            float next = ClientLodRamp.Next(_lastLod, lod, target, remaining, _interval, seconds);
            if (next > lod && _setFrameLod != null &&
                tasks.TryGetTaskProgress("LoadMeshes", out float progress) && progress < 1f)
            {
                _setFrameLod(renderer, next);
                _advanced++;
            }
            _lastLod = renderer.frameLod;
            _interval = seconds;

            if (now < _nextReport) return;
            _nextReport = now + 4;
            Log.Info($"[MapLoad] {_clock.ElapsedMilliseconds}ms, frames={_frames}, accelerated={_advanced}, " +
                     $"simulation={tasks.GetTaskProgress("LoadSimulation"):P1}, " +
                     $"textures={tasks.GetTaskProgress("LoadTextures"):P1}, " +
                     $"meshes={tasks.GetTaskProgress("LoadMeshes"):P1}, " +
                     $"remaining={remaining}, LOD={_lastLod:F3}/{target:F3}.");
        }
    }
}
