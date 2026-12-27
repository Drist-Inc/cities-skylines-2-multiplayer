extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CS2M.Injections;
using ModAssembly::HarmonyLib;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ClientMapLoadingTailTests
    {
        [TestCase(3, 6)]
        [TestCase(6, 6)]
        [TestCase(10, 10)]
        [TestCase(15, 15)]
        [TestCase(25, 25)]
        [TestCase(26, 30)]
        [TestCase(30, 30)]
        [TestCase(60, 30)]
        public void OnlySlowClientsCanShortenTheFinalWait(int fps, int expected)
        {
            var hold = new LoadingScreenHold();
            int i = 0;
            while (i < 30 && !hold.CanFinish(200 + i, 90000 + i * 1000 / fps)) i++;
            Assert.That(i, Is.EqualTo(expected));
        }

        [Test]
        public void SixFramesAndOneSecondMustBothHavePassedSinceTheTailBegan()
        {
            var hold = new LoadingScreenHold();
            for (int i = 0; i <= 6; i++)
                Assert.That(hold.CanFinish(i, 50000 + 100 * i), Is.False);
            Assert.That(hold.CanFinish(7, 50999), Is.False);
            Assert.That(hold.CanFinish(8, 51000), Is.True);

            var next = new LoadingScreenHold();
            for (int i = 0; i <= 10; i++)
                Assert.That(next.CanFinish(i / 2, 60000 + 250 * i), Is.False);
            Assert.That(next.CanFinish(6, 63000), Is.True);
        }

        [Test]
        public void FramesWithoutSixYieldContinuationsCannotCloseTheScreen()
        {
            var hold = new LoadingScreenHold();
            for (int i = 0; i < 6; i++)
                Assert.That(hold.CanFinish(i * 2, i * 500), Is.False);
            Assert.That(hold.CanFinish(12, 3000), Is.True);
        }

#if NET472
        // Harmony 2.2 initializes its runtime detours even when reading IL.
        // Run this integration test on the mod's target runtime only.
        [Test]
        public void MatchesTheGamesFinalYieldLoopAndRejectsChanges()
        {
            var screen = Type.GetType("Game.SceneFlow.LoadingScreen, Game");
            var machine = screen?.GetMethod("Execute")?.GetCustomAttribute<AsyncStateMachineAttribute>();
            var moveNext = machine?.StateMachineType.GetMethod("MoveNext",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext?.GetMethodBody()?.GetILAsByteArray()?.Length is not > 100)
                Assert.Ignore("Requires the implementation of Game.dll, not a reference assembly.");

            List<CodeInstruction> code;
            try { code = PatchProcessor.GetOriginalInstructions(moveNext); }
            catch (FileNotFoundException ex) when (ex.FileName?.StartsWith("netstandard, Version=2.1.", StringComparison.Ordinal) == true)
            {
                Assert.Ignore("The test host lacks Unity's .NET Standard 2.1 facade.");
                return;
            }
            int limit = ClientMapLoadingTail.FindLimit(code);
            Assert.That(limit, Is.GreaterThan(0));
            Assert.That(code[limit].LoadsConstant(30L), Is.True);

            var branch = code[limit + 1];
            code[limit + 1] = new CodeInstruction(OpCodes.Bge, branch.operand);
            Assert.That(ClientMapLoadingTail.FindLimit(code), Is.EqualTo(-1));
            code[limit + 1] = branch;
            code.Add(new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)30));
            Assert.That(ClientMapLoadingTail.FindLimit(code), Is.EqualTo(-1));
            code.RemoveAt(code.Count - 1);
            code[limit - 45] = new CodeInstruction(OpCodes.Nop);
            Assert.That(ClientMapLoadingTail.FindLimit(code), Is.EqualTo(-1));
        }
#endif
    }
}
