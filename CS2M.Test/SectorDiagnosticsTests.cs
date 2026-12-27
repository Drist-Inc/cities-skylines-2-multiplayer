using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class SectorDiagnosticsTests
    {
        [Test]
        public void EmptyRegistryAfterUnloadCannotReplaceAnIncompleteSurvey()
        {
            var stream = new ConstructionReceiver();
            stream.Reset(32);
            stream.Accept(33);
            stream.Complete(33, ConstructionReceiver.IncompleteBindings);
            stream.Accept(34);
            stream.Complete(34);
            var history = new ConstructionHistory();
            history.Record(new ToolActionCommand { SenderId = 1, ActionSeq = 9, Revision = 33 },
                "failed", ConstructionReceiver.IncompleteBindings);

            var report = SectorDiagnostics.BeginReport(stream, history, 209345, 209561, 1, 2, false).ToString();
            Assert.That(report, Does.Contain("received=34 processed=34 applied=32 failed=33"));
            Assert.That(report, Does.Contain("failureReason=" + ConstructionReceiver.IncompleteBindings));
            Assert.That(report, Does.Contain("complete=False localCount=209345 hostCount=209561"));
            Assert.That(report, Does.Contain("revision=33 playerId=1 seq=9 result=failed reason=" +
                ConstructionReceiver.IncompleteBindings));

            Assert.That(SectorDiagnostics.BeginReport(stream, history, 0, 209561, 0, 2, false), Is.Null);
            Assert.That(stream.AppliedThrough, Is.EqualTo(32));
            Assert.That(stream.FailedRevision, Is.EqualTo(33));
        }

        [Test]
        public void HostRejectionCannotInsertAdditionalHistoryLines()
        {
            var history = new ConstructionHistory();
            history.Record(new ToolActionCommand { ActionSeq = 1 }, "rejected", "Target changed\r\nrevision=123");
            history.Record(new ToolActionCommand { ActionSeq = 2 }, "rejected", new string('x', 500) + "tail");
            string report = SectorDiagnostics.BeginReport(new ConstructionReceiver(), history, 1, 1, 7, 8, true).ToString();
            Assert.That(report, Does.Contain("result=rejected reason=Target changed"));
            Assert.That(report, Does.Not.Contain("revision=123"));
            Assert.That(report, Does.Not.Contain("tail"));
        }
    }
}
