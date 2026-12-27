using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class BackgroundSessionTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void LostFocusAndReconnectPreserveTheOriginalSetting(bool original)
        {
            bool enabled = original;
            var session = new BackgroundSession(() => enabled, value => enabled = value);
            Assert.That(session.SetActive(true), Is.True);
            Assert.That(enabled, Is.True);
            Assert.That(session.SetActive(true), Is.False);
            enabled = false;
            session.Refresh();
            Assert.That(enabled, Is.True);
            Assert.That(session.SetActive(false), Is.True);
            Assert.That(enabled, Is.EqualTo(original));
            enabled = !original;
            session.Refresh();
            Assert.That(session.SetActive(false), Is.False);
            Assert.That(enabled, Is.EqualTo(!original));
        }
    }
}
