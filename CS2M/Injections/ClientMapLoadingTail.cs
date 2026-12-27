using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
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
    // The loop test runs once before the first Yield. Count real frames as well
    // as continuations, since Unity can run several continuations in one frame.
    internal struct LoadingScreenHold
    {
        internal const int Original = 30;
        internal const int Minimum = 6;
        private int _checks, _firstFrame;
        private long _start;

        internal bool CanFinish(int frame, long nowMs)
        {
            if (_checks++ == 0)
            {
                _firstFrame = frame;
                _start = nowMs;
            }
            long elapsed = nowMs - _start;
            long frames = (long)frame - _firstFrame;
            return _checks > Minimum && _checks <= Original && frames >= Minimum &&
                   elapsed >= 1000 && elapsed >= frames * 40; // Average at most 25 FPS.
        }
    }

    [HarmonyPatch]
    internal static class ClientMapLoadingTail
    {
        private static MethodInfo _moveNext;

        private static bool Prepare()
        {
            var execute = typeof(LoadingScreen).GetMethod(nameof(LoadingScreen.Execute),
                new[] { typeof(GameManager), typeof(CancellationToken) });
            _moveNext = execute?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                .GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return _moveNext != null;
        }

        private static MethodBase TargetMethod() => _moveNext;

        // Optional patch. A different compiler or a competing patch must not
        // prevent the rest of the mod from loading.
        private static Exception Cleanup(Exception exception)
        {
            if (exception != null)
                Log.Warn($"[MapLoad] Default loading screen ({exception.GetType().Name}).");
            return null;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            int limit = FindLimit(code);
            if (limit < 0)
            {
                Log.Warn("[MapLoad] Unrecognized loading screen. Keeping the original wait.");
                return code;
            }
            // Same stack effect as ldc.i4.s 30. Keep all labels, exception
            // regions, progress checks, cancellation and scoped disposals.
            code[limit].opcode = OpCodes.Call;
            code[limit].operand = AccessTools.Method(typeof(ClientMapLoadingTail), nameof(TailLimit));
            return code;
        }

        // Match the exact 1.7.0f1 loop following Poll and the three final
        // SetProgress(..., 1f) calls. Never replace a standalone constant.
        internal static int FindLimit(List<CodeInstruction> code)
        {
            static bool IsThirty(CodeInstruction c) => c.opcode == OpCodes.Ldc_I4_S &&
                c.LoadsConstant((long)LoadingScreenHold.Original);
            int limit = code.FindIndex(IsThirty);
            if (limit < 69 || limit + 2 >= code.Count || limit != code.FindLastIndex(IsThirty)) return -1;
            int poll = limit - 69;
            if (code[poll].opcode != OpCodes.Call || code[poll].operand is not MethodInfo check ||
                check.DeclaringType != typeof(LoadingScreen) ||
                !check.Name.StartsWith("<Execute>g__Poll|", StringComparison.Ordinal) ||
                code[poll + 1].opcode != OpCodes.Brtrue) return -1;
            for (int i = 0; i < 3; i++)
            {
                int call = poll + 6 + i * 5;
                if (!code[call - 2].LoadsConstant((long)i) || !code[call - 1].LoadsConstant(1d) ||
                    code[call].operand is not MethodInfo progress || progress.DeclaringType != typeof(OverlayBindings) ||
                    progress.Name != nameof(OverlayBindings.SetProgress)) return -1;
            }

            if (code[limit - 1].opcode != OpCodes.Ldfld || code[limit - 1].operand is not FieldInfo counter ||
                counter.FieldType != typeof(int) || !code[limit - 50].StoresField(counter) ||
                !code[limit - 51].LoadsConstant(0L) || !code[limit - 9].LoadsField(counter) ||
                !code[limit - 8].LoadsConstant(1L) || code[limit - 7].opcode != OpCodes.Add ||
                !code[limit - 3].StoresField(counter) || code[limit + 1].opcode != OpCodes.Blt ||
                code[limit + 1].operand is not Label loop || !code[limit - 48].labels.Contains(loop) ||
                !code[limit - 46].Calls(AccessTools.Method(typeof(CancellationToken), nameof(CancellationToken.ThrowIfCancellationRequested))) ||
                !code[limit - 45].Calls(AccessTools.Method(typeof(Task), nameof(Task.Yield))) ||
                code[limit + 2].opcode != OpCodes.Leave_S) return -1;
            return limit;
        }

        private static int TailLimit()
        {
            var load = ClientMapLoading.Active;
            if (load == null) return LoadingScreenHold.Original;
            try
            {
                if (!load.ScreenHold.CanFinish(UnityEngine.Time.frameCount, load.ElapsedMs))
                    return LoadingScreenHold.Original;
                var player = NetworkInterface.Instance.LocalPlayer;
                var manager = GameManager.instance;
                if (player.PlayerType != PlayerType.CLIENT || player.PlayerStatus != PlayerStatus.LOADING_MAP ||
                    !manager.isGameLoading || manager.gameMode != GameMode.Game ||
                    manager.userInterface?.appBindings?.activeUI != "Game") return LoadingScreenHold.Original;

                var world = World.DefaultGameObjectInjectionWorld;
                var renderer = world?.GetExistingSystemManaged<RenderingSystem>();
                if (renderer == null || !(renderer.frameLod >= renderer.levelOfDetail) ||
                    world.GetExistingSystemManaged<BatchMeshSystem>()?.loadingRemaining != 0)
                    return LoadingScreenHold.Original;

                // Repeat the same group checks as LoadingScreen.Poll. Completed
                // groups can already have been pruned by Colossal.TaskManager.
                var tasks = TaskManager.instance;
                if (tasks.GetTaskProgress(ProgressTracker.Group.Group1) >= 1f &&
                    tasks.GetTaskProgress(ProgressTracker.Group.Group2) >= 1f &&
                    tasks.GetTaskProgress(ProgressTracker.Group.Group3) >= 1f)
                {
                    Log.Info($"[MapLoad] Shortened final loading screen wait at {load.ElapsedMs}ms.");
                    return LoadingScreenHold.Minimum;
                }
            }
            catch (Exception) { return LoadingScreenHold.Original; }
            return LoadingScreenHold.Original;
        }
    }
}
