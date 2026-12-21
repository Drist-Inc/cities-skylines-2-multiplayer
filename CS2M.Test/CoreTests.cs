using System;
using CS2M.API.Helpers;
using CS2M.Helpers;
using CS2M.Util;
using NUnit.Framework;

namespace CS2M.Test
{
    public class CoreTests
    {
        [Test]
        public void IgnoreHelper_NestedScopesAndExceptions()
        {
            IgnoreHelper.Instance.ResetIgnore();
            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);

            using (IgnoreHelper.Instance.Scope())
            {
                Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
                Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.True);

                using (IgnoreHelper.Instance.Scope("road"))
                {
                    Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
                    Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.False);
                    Assert.That(IgnoreHelper.Instance.IsIgnored("building"), Is.True);
                }

                Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.True);
            }

            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);
        }

        [Test]
        public unsafe void SlicedPacketStream_RoundTripNonAlignedLength()
        {
            const int sliceSize = 100;
            const int payloadLen = 257; // 2 full slices + 57-byte tail slice

            byte[] original = new byte[payloadLen];
            for (int i = 0; i < payloadLen; i++)
            {
                original[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var writerStream = new SlicedPacketStream(sliceSize);
            writerStream.Write(original, 0, original.Length);
            writerStream.Flush();

            var slices = writerStream.GetSlices();
            Assert.That(slices.Count, Is.EqualTo(3));
            Assert.That(slices[0].Length, Is.EqualTo(100));
            Assert.That(slices[1].Length, Is.EqualTo(100));
            Assert.That(slices[2].Length, Is.EqualTo(57));
            Assert.That(writerStream.Length, Is.EqualTo(payloadLen));

            var readerStream = new SlicedPacketStream(sliceSize);
            foreach (byte[] slice in slices)
            {
                Assert.That(readerStream.AppendSlice(slice), Is.True);
            }

            Assert.That(readerStream.Length, Is.EqualTo(payloadLen));

            byte[] output = new byte[payloadLen];
            fixed (byte* ptr = output)
            {
                int read = readerStream.Read(ptr, payloadLen);
                Assert.That(read, Is.EqualTo(payloadLen));
            }

            Assert.That(output, Is.EqualTo(original));
        }

        [Test]
        public void LocaleLoader_ParsesFlatJsonWithEscapes()
        {
            const string sample = "{\n  \"A.Key\": \"Hello\\nWorld\",\n  \"B.Key\": \"Quote: \\\"ok\\\"\",\n  \"RU.Key\": \"Привет\"\n}";
            var dict = LocaleLoader.ParseFlatJsonObject(sample);
            Assert.That(dict["A.Key"], Is.EqualTo("Hello\nWorld"));
            Assert.That(dict["B.Key"], Is.EqualTo("Quote: \"ok\""));
            Assert.That(dict["RU.Key"], Is.EqualTo("Привет"));
        }
    }
}
