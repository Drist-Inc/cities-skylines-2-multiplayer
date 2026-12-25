using System;
using CS2M.API.Commands;

namespace CS2M.Commands.Data.Internal
{
    /// <summary>
    ///     A complete, disposable road preview. Empty payloads clear the preview.
    ///     Each cubic has four XYZ points stored as signed 24-bit centimetres.
    /// </summary>
    public sealed class PlayerRoadPreviewCommand : CommandBase
    {
        public const int MaxSegments = 14;
        private const int ValuesPerSegment = 12;
        private const int MaxCentimetres = 65536 * 100;
        private byte[] _payload;
        private float[] _decoded;

        public uint Sequence { get; set; }
        public bool Utility { get; set; }

        // Even a full snapshot is just 504 bytes before the command envelope.
        public byte[] Payload
        {
            get => _payload;
            set
            {
                _payload = value;
                _decoded = null;
            }
        }

        // Decoded coordinates stay local.
        internal float[] Curves
        {
            get => _decoded ??= Decode(Payload);
            set => Payload = Encode(value);
        }

        private static byte[] Encode(float[] curves)
        {
            if (curves == null || curves.Length > ValuesPerSegment * MaxSegments ||
                curves.Length % ValuesPerSegment != 0) return null;
            if (curves.Length == 0) return Array.Empty<byte>();

            var bytes = new byte[curves.Length * 3];
            for (int i = 0; i < curves.Length; i++)
            {
                double cm = curves[i] * 100.0;
                if (double.IsNaN(cm) || Math.Abs(cm) > MaxCentimetres) return null;

                int value = (int)Math.Round(cm);
                bytes[3 * i] = unchecked((byte)value);
                bytes[3 * i + 1] = unchecked((byte)(value >> 8));
                bytes[3 * i + 2] = unchecked((byte)(value >> 16));
            }
            return bytes;
        }

        private static float[] Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length > 3 * ValuesPerSegment * MaxSegments ||
                bytes.Length % (3 * ValuesPerSegment) != 0) return null;
            if (bytes.Length == 0) return Array.Empty<float>();

            var curves = new float[bytes.Length / 3];
            for (int i = 0; i < curves.Length; i++)
            {
                int high = unchecked((sbyte)bytes[3 * i + 2]);
                int cm = bytes[3 * i] | (bytes[3 * i + 1] << 8) | (high << 16);
                if (Math.Abs(cm) > MaxCentimetres) return null;
                curves[i] = cm / 100f;
            }
            return curves;
        }
    }
}
