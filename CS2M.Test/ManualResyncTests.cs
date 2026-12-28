using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ManualResyncTests
    {
        // A request can start long after the game clock passed the one-minute limit.
        private const long StartAt = 2_700_000;

        [Test]
        public void BackgroundTrafficCannotStartARepairOrReload()
        {
            var sync = new ManualResync();
            Assert.That(sync.Start(ResyncOrigin.Unspecified, StartAt), Is.False);
            Assert.That(sync.Start((ResyncOrigin)255, StartAt), Is.False);
            sync.Progress(StartAt);
            sync.Observe(0, StartAt, matches: false, applied: false, unavailable: true);
            Assert.That(sync.Poll(StartAt + 120_000, 42, false), Is.Null);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Idle));
        }

        [TestCase(ResyncOrigin.Toolbar)]
        [TestCase(ResyncOrigin.Chat)]
        public void UnavailableHistoryRequestsOneReloadOnlyAfterNotice(ResyncOrigin origin)
        {
            var sync = new ManualResync();
            Assert.That(sync.Start(origin, StartAt), Is.True);
            Assert.That(sync.Start(ResyncOrigin.Chat, StartAt), Is.False);
            var probe = sync.Poll(StartAt, 57, false);
            Assert.That(probe, Is.Not.Null);
            Assert.That(probe.Origin, Is.EqualTo(origin));
            Assert.That(probe.MissingOnly, Is.True);
            Assert.That(probe.AfterRevision, Is.EqualTo(57));
            Assert.That(probe.RepairId, Is.EqualTo(sync.Id).And.Positive);

            const long notice = StartAt + 50;
            sync.Observe(probe.RepairId, notice, matches: false, applied: false, unavailable: true);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Fallback));
            sync.Observe(probe.RepairId, notice + 100, matches: true, applied: true, unavailable: false);
            Assert.That(sync.Poll(notice + 1799, 57, false), Is.Null);
            var full = sync.Poll(notice + 1800, 57, false);
            Assert.That(full, Is.Not.Null);
            Assert.That(full.Origin, Is.EqualTo(origin));
            Assert.That(full.MissingOnly, Is.False);
            Assert.That(full.AfterRevision, Is.Zero);
            Assert.That(full.RepairId, Is.Zero);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Waiting));
            Assert.That(sync.Start(origin, notice + 1801), Is.False);
            Assert.That(sync.Poll(notice + 1801, 57, false), Is.Null);
            Assert.That(sync.Poll(notice + 120_000, 57, false), Is.Null);
        }

        [Test]
        public void ProbesFollowTheLatestRevisionAndWaitForTheSurvey()
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Toolbar, StartAt);
            var first = sync.Poll(StartAt, 3, false);
            Assert.That(first, Is.Not.Null);
            Assert.That(sync.Poll(StartAt + 1999, 4, false), Is.Null);
            Assert.That(sync.Poll(StartAt + 2000, 5, true), Is.Null);
            var next = sync.Poll(StartAt + 2001, 6, false);
            Assert.That(next, Is.Not.Null);
            Assert.That(next.MissingOnly, Is.True);
            Assert.That(next.RepairId, Is.EqualTo(first.RepairId));
            Assert.That(next.AfterRevision, Is.EqualTo(6));
        }

        [Test]
        public void OnlyCurrentConfirmationAfterReplayCompletesWithoutReload()
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Chat, StartAt);
            int previous = sync.Id;
            sync.Reset();
            sync.Start(ResyncOrigin.Toolbar, StartAt + 1);
            Assert.That(sync.Id, Is.Not.EqualTo(previous));
            sync.Observe(previous, StartAt + 2, matches: false, applied: false, unavailable: true);
            sync.Observe(previous, StartAt + 3, matches: true, applied: true, unavailable: false);
            sync.Observe(0, StartAt + 4, matches: true, applied: true, unavailable: false);
            sync.Observe(sync.Id, StartAt + 5, matches: true, applied: false, unavailable: false);
            sync.Observe(sync.Id, StartAt + 6, matches: false, applied: true, unavailable: false);
            Assert.That(sync.Checking, Is.True);

            const long verified = StartAt + 7;
            sync.Observe(sync.Id, verified, matches: true, applied: true, unavailable: false);
            sync.Observe(sync.Id, verified + 1, matches: false, applied: true, unavailable: true);
            Assert.That(sync.Poll(verified + 1799, 12, false), Is.Null);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Verified));
            Assert.That(sync.Poll(verified + 1800, 12, false), Is.Null);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Idle));
            Assert.That(sync.Poll(verified + 120_000, 12, false), Is.Null);
        }

        [Test]
        public void ResetDuringNoticeCancelsThePendingReloadAndIgnoresLateReplies()
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Toolbar, StartAt);
            int id = sync.Id;
            sync.Observe(id, StartAt + 1, matches: false, applied: false, unavailable: true);
            sync.Reset();
            sync.Observe(id, StartAt + 2, matches: false, applied: false, unavailable: true);
            Assert.That(sync.Poll(StartAt + 5000, 1, false), Is.Null);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Idle));
            Assert.That(sync.Start(ResyncOrigin.Chat, StartAt + 5001), Is.True);
        }

        [TestCase(false, 35_000)]
        [TestCase(true, 60_000)]
        public void RepairExpiresOnInactivityOrAbsoluteLimitEvenDuringSurvey(bool continuous, int limit)
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Toolbar, StartAt);
            Assert.That(sync.Poll(StartAt, 6, true), Is.Null);
            Assert.That(sync.Checking, Is.True);
            sync.Progress(StartAt + 10_000);
            if (continuous)
            {
                sync.Progress(StartAt + 30_000);
                sync.Progress(StartAt + 50_000);
            }
            long deadline = StartAt + limit;
            Assert.That(sync.Poll(deadline - 1, 6, true), Is.Null);
            Assert.That(sync.Checking, Is.True);
            Assert.That(sync.Poll(deadline, 6, true), Is.Null);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Fallback));
            Assert.That(sync.Poll(deadline + 1799, 6, false), Is.Null);
            var full = sync.Poll(deadline + 1800, 6, false);
            Assert.That(full, Is.Not.Null);
            Assert.That(full.MissingOnly, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReceivingOrApplyingNewRevisionsExtendsTheIdleLimitButDuplicatesDoNot(bool receiving)
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Chat, StartAt);
            sync.Poll(StartAt, 20, false);
            sync.ObserveProcessed(StartAt, 10);
            long received = receiving ? 21 : 20;
            long processed = receiving ? 10 : 11;
            sync.ObserveProcessed(StartAt + 20000, processed);
            sync.Poll(StartAt + 20000, received, false);
            sync.ObserveProcessed(StartAt + 30000, processed);
            sync.Poll(StartAt + 30000, received, true);
            Assert.That(sync.Checking, Is.True);
            sync.Poll(StartAt + 44999, received, true);
            Assert.That(sync.Checking, Is.True);
            sync.Poll(StartAt + 45000, received, true);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Fallback));
        }

        [Test]
        public void ContinuousReplayStillHonorsTheOverallLimitAndANewRequestStartsFresh()
        {
            var sync = new ManualResync();
            sync.Start(ResyncOrigin.Toolbar, StartAt);
            for (int i = 0; i <= 6; i++)
                sync.Poll(StartAt + i * 10000, 50 + i, true);
            Assert.That(sync.Stage, Is.EqualTo(ResyncStage.Fallback));
            sync.Reset();
            long restart = StartAt + 65000;
            sync.Start(ResyncOrigin.Chat, restart);
            sync.Poll(restart, 1, false);
            sync.Poll(restart + 24000, 2, false);
            sync.Poll(restart + 25000, 2, true);
            Assert.That(sync.Checking, Is.True);
        }
    }
}
