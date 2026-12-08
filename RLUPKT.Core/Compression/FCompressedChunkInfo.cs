using RLUPKT.Core.UPKTTypes;
using RLUPKT.Core.UTypes;
using System.IO;

namespace RLUPKT.Core.Compression
{
    // Compressed data info
    // Rocket League stores this in the encrypted data rather than in the file summary
    public class FCompressedChunkInfo : IUESerializable
	{
		public long UncompressedOffset, CompressedOffset;
		public int UncompressedSize, CompressedSize;
		// LicenseeVersion >= 34 (RL packages patched in 2024-2026): 12 more bytes per record, zeros so far
		public int Unknown34A, Unknown34B, Unknown34C;
		private UPKHeader Sum;

		// First licensee version whose chunk records are 36 bytes instead of 24.
		// Checked against RL's CookedPCConsole on 2026-11-19: 29/31/32 = 24 bytes, 34 = 36 bytes.
		public const int LicenseeVersionWithExtraChunkFields = 34;

		public FCompressedChunkInfo() { }

		public FCompressedChunkInfo(UPKHeader InSum)
		{
			Sum = InSum;
		}

		public void Deserialize(BinaryReader Reader)
		{
			UncompressedOffset = Sum.LicenseeVersion >= 22 ? Reader.ReadInt64() : Reader.ReadInt32();
			UncompressedSize = Reader.ReadInt32();
			CompressedOffset = Sum.LicenseeVersion >= 22 ? Reader.ReadInt64() : Reader.ReadInt32();
			CompressedSize = Reader.ReadInt32();
			if (Sum.LicenseeVersion >= LicenseeVersionWithExtraChunkFields)
			{
				Unknown34A = Reader.ReadInt32();
				Unknown34B = Reader.ReadInt32();
				Unknown34C = Reader.ReadInt32();
			}
		}
	}
}
