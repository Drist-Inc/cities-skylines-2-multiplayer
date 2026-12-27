using CS2M.API.Networking;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class JoinMenuTests
    {
        [TestCase(PlayerStatus.GET_SERVER_INFO, true)]
        [TestCase(PlayerStatus.DIRECT_CONNECT, true)]
        [TestCase(PlayerStatus.CONNECTION_ESTABLISHED, true)]
        [TestCase(PlayerStatus.WAITING_TO_JOIN, true)]
        [TestCase(PlayerStatus.DOWNLOADING_MAP, true)]
        [TestCase(PlayerStatus.LOADING_MAP, false)]
        [TestCase(PlayerStatus.PLAYING, false)]
        [TestCase(PlayerStatus.BLOCKED, false)]
        [TestCase(PlayerStatus.INACTIVE, false)]
        public void BackOnlyCancelsAnUnfinishedJoin(PlayerStatus status, bool cancel)
        {
            Assert.That(LocalPlayer.CanCancelJoin(status), Is.EqualTo(cancel));
        }
    }
}
