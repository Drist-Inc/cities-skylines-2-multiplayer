using System;
using System.Linq;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class PanelInboxTests
    {
        [Test]
        public void AllCityCommandsGoThroughTheSafePhase()
        {
            Type city = typeof(CustomNameCommand);
            var commands = city.Assembly.GetTypes().Where(t => !t.IsAbstract && t.Namespace == city.Namespace &&
                typeof(CommandBase).IsAssignableFrom(t)).ToArray();
            Assert.That(commands.Length, Is.GreaterThanOrEqualTo(13));
            foreach (var type in commands)
                Assert.That(NetworkManager.RequiresPanelPhase((CommandBase)Activator.CreateInstance(type)), Is.True, type.Name);
        }

        [Test]
        public void RenameAfterMissedCreationWaitsForReplayButNotForLaterEdits()
        {
            var stream = new ConstructionReceiver();
            stream.Reset(31);
            stream.Observe(33);
            var inbox = new PanelInbox();
            var rename = new CustomNameCommand { TargetNetId = 12 };
            inbox.Enqueue(null, rename, null, 1, stream);
            Assert.That(inbox.TryTake(1, stream, out _), Is.False);
            stream.Accept(32);
            stream.Accept(33);
            stream.Accept(34);
            stream.Complete(32);
            Assert.That(inbox.TryTake(1, stream, out _), Is.False);
            stream.Complete(33);
            Assert.That(inbox.TryTake(1, stream, out var item), Is.True);
            Assert.That(item.command, Is.SameAs(rename));
            Assert.That(inbox.Count, Is.Zero);
        }

        [Test]
        public void GlobalCommandsDoNotRequireEntitiesAndStaleActionsCanBeDiscarded()
        {
            var inbox = new PanelInbox();
            var stream = new ConstructionReceiver();
            stream.Observe(200);
            inbox.Enqueue(null, new CustomNameCommand { IsCityTarget = true }, null, 1, stream);
            Assert.That(inbox.TryTake(1, stream, out _), Is.True);
            inbox.Enqueue(null, new RouteColorCommand(), null, 1, stream);
            Assert.That(inbox.TryTake(1, stream, out _), Is.False);
            stream.Reset(0);
            Assert.That(inbox.TryTake(2, stream, out var stale), Is.True);
            Assert.That(stale.session, Is.EqualTo(1));
        }

        [Test]
        public void OverflowNeverEvictsEarlierPanelChanges()
        {
            var inbox = new PanelInbox();
            var first = new TaxRateCommand();
            for (int i = 0; i < PanelInbox.PerPeer; i++)
                Assert.That(inbox.Enqueue(null, i == 0 ? first : new TaxRateCommand(), null, 1, null), Is.True);
            Assert.That(inbox.Enqueue(null, new TaxRateCommand(), null, 1, null), Is.False);
            Assert.That(inbox.TryTake(1, new ConstructionReceiver(), out var item), Is.True);
            Assert.That(item.command, Is.SameAs(first));
            inbox.Clear();
            Assert.That(inbox.Count, Is.Zero);
        }
    }
}
