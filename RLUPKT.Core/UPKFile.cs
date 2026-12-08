using ICSharpCode.SharpZipLib.Zip.Compression.Streams;
using RLUPKT.Core.Compression;
using RLUPKT.Core.Encryption;
using RLUPKT.Core.UPKTTypes;
using RLUPKT.Core.UTypes;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;



namespace RLUPKT.Core
{
    [Flags]
    public enum DeserializationState
    {
        None = 0,
        Header = 1,
        Decrypted = 2,
        Inflated = 4,
    }

    [Flags]
    public enum DecryptionState
    {
        None = 0,
        Success = 1,
        NoMatchingKeys = 2,
        FileMissing = 3
    }

    public class UPKFile
    {
        public string FilePath { get; private set; }
        public UPKHeader Header { get; private set; }
        public DeserializationState DeserializationState { get; private set; }

        private int EncryptedSize
        {
            get
            {
                if (!IsHeaderDeserialized)
                {
                    DeserializeHeader();
                }
                var _encryptedSize = Header.TotalHeaderSize - Header.GarbageSize - Header.NameOffset;
                _encryptedSize = (_encryptedSize + 15) & ~15; // Round up to the next block
                return _encryptedSize;
            }
        }

        public UPKFile(string upkFilePath)
        {
            FilePath = upkFilePath;
        }

        public void DeserializeHeader()
        {
            using (var binaryReader = new BinaryReader(File.OpenRead(FilePath)))
            {
                DeserializeHeader(binaryReader);
            }
        }

        private void DeserializeHeader(BinaryReader binaryReader)
        {
            Header = new UPKHeader();
            Header.Deserialize(binaryReader);
            DeserializationState |= DeserializationState.Header;
        }

        public bool IsHeaderDeserialized => ((DeserializationState & DeserializationState.Header) != 0);

        public bool IsCompresionTypeSupported
        {
            get
            {
                if (!IsHeaderDeserialized)
                {
                    DeserializeHeader();
                }
                return ((Header.CompressionFlags & ECompressionFlags.COMPRESS_ZLIB) != 0);
            }
        }

        private void Decrypt<T>(ICryptoTransform decryptor, T outputStream) where T : Stream
        {
            if (!IsHeaderDeserialized)
            {
                DeserializeHeader();
            }
            //if (!IsCompresionTypeSupported)
            //{
            //    throw new InvalidDataException($"Unsupported CompressionFlags: {Header.CompressionFlags}");
            //}
            //Decrypt encrypted data.
            var decryptedData = DecryptData(decryptor);
            DeserializationState |= DeserializationState.Decrypted;

            //Deserialize compressed chunk info
            var chunkInfo = DeserializeCompressedChunkInfo(decryptedData);

            //Uncompress and save to output
            UncompressAndWrite(outputStream, decryptedData, chunkInfo);
            DeserializationState |= DeserializationState.Inflated;
        }

        public DecryptionState Decrypt<T>(T outputStream) where T : Stream
        {
            if (AESKeys.KeyList.Count == 0)
            {
                AESKeys.InitKeys();
            }

            // Pick the key by checking the decrypted name table, then unpack ONCE.
            // The old loop treated any unpack error as "wrong key" and retried every key in keys.txt,
            // so a format change (licensee 34 chunk records) turned into ~1100 garbage unpacks and a
            // multi-GB runaway.
            // Contract kept from the original: never throw, return NoMatchingKeys on failure.
            // Eliot.UELib's LoadPackage returns null (package skipped) for NoMatchingKeys, but falls back
            // to a full plain load if this throws - which breaks on RL's plain EngineMaterials/EngineResources.
            var fileName = Path.GetFileName(FilePath);
            int keyIndex;
            try
            {
                keyIndex = FindKeyIndex();
            }
            catch (FileNotFoundException e)
            {
                Console.WriteLine($"Missing file!: {e.FileName}");
                return DecryptionState.FileMissing;
            }
            catch (Exception)
            {
                return DecryptionState.NoMatchingKeys; // header is not an RL package summary
            }

            if (keyIndex < 0)
            {
                if (!isPlainPackage)
                {
                    Console.WriteLine($"No key in keys.txt decrypts {fileName} ({AESKeys.KeyList.Count} keys tried); skipping it.");
                }
                return DecryptionState.NoMatchingKeys;
            }

            try
            {
                Decrypt(new RLDecryptor().GetCryptoTransform(AESKeys.KeyList[keyIndex]), outputStream);
            }
            catch (FileNotFoundException e)
            {
                Console.WriteLine($"Missing file!: {e.FileName}");
                return DecryptionState.FileMissing;
            }
            catch (Exception e)
            {
                Console.WriteLine($"{fileName}: key found but unpacking failed (package version {Header.FileVersion}/{Header.LicenseeVersion}): {e.Message}");
                return DecryptionState.NoMatchingKeys;
            }
            AESKeys.KeyListSuccessCount[keyIndex] += 1;
            return DecryptionState.Success;
        }

        // Set by FindKeyIndex when the name table is readable without decryption (plain UDK package).
        private bool isPlainPackage;

        // Returns the index in AESKeys.KeyList of the key that turns the start of the encrypted
        // block into a valid name table, or -1 if none does.
        private int FindKeyIndex()
        {
            if (!IsHeaderDeserialized)
            {
                DeserializeHeader();
            }
            var probeSize = Math.Min(EncryptedSize, 4096) & ~15;
            if (probeSize <= 0)
            {
                return -1;
            }
            var probe = new byte[probeSize];
            using (var binaryReader = new BinaryReader(File.OpenRead(FilePath)))
            {
                binaryReader.BaseStream.Position = Header.NameOffset;
                if (binaryReader.Read(probe, 0, probe.Length) != probe.Length)
                {
                    return -1;
                }
            }
            isPlainPackage = LooksLikeNameTable(probe, Math.Min(Header.NameCount, 4));
            if (isPlainPackage)
            {
                return -1;
            }
            for (int i = 0; i < AESKeys.KeyList.Count; i++)
            {
                var key = AESKeys.KeyList[i];
                if (key == null || key.Length != 32)
                {
                    continue;
                }
                var plain = new RLDecryptor().GetCryptoTransform(key).TransformFinalBlock(probe, 0, probe.Length);
                if (LooksLikeNameTable(plain, Math.Min(Header.NameCount, 4)))
                {
                    return i;
                }
            }
            return -1;
        }

        // A name table entry is an FString (int32 length incl. terminator, then ASCII or UTF-16 text)
        // followed by 8 bytes of object flags.
        private static bool LooksLikeNameTable(byte[] data, int entriesToCheck)
        {
            if (entriesToCheck <= 0)
            {
                return false;
            }
            var pos = 0;
            var checkedEntries = 0;
            while (checkedEntries < entriesToCheck && pos + 4 <= data.Length)
            {
                var length = BitConverter.ToInt32(data, pos);
                pos += 4;
                if (length > 0 && length <= 1024)
                {
                    if (pos + length > data.Length)
                    {
                        break;
                    }
                    if (data[pos + length - 1] != 0)
                    {
                        return false;
                    }
                    for (var c = pos; c < pos + length - 1; c++)
                    {
                        if (data[c] < 32 || data[c] > 126)
                        {
                            return false;
                        }
                    }
                    pos += length + 8;
                }
                else if (length < 0 && length >= -1024)
                {
                    var bytes = -length * 2;
                    if (pos + bytes > data.Length)
                    {
                        break;
                    }
                    if (data[pos + bytes - 2] != 0 || data[pos + bytes - 1] != 0)
                    {
                        return false;
                    }
                    pos += bytes + 8;
                }
                else
                {
                    return false;
                }
                checkedEntries++;
            }
            return checkedEntries > 0;
        }

        private byte[] DecryptData(ICryptoTransform decryptor)
        {
            var encryptedData = new byte[EncryptedSize];
            using (var binaryReader = new BinaryReader(File.OpenRead(FilePath)))
            {
                if (!IsHeaderDeserialized)
                {
                    binaryReader.BaseStream.Position = 0;
                    DeserializeHeader(binaryReader);
                }
                binaryReader.BaseStream.Position = Header.NameOffset;
                binaryReader.Read(encryptedData, 0, encryptedData.Length);
            }
            return decryptor.TransformFinalBlock(encryptedData, 0, encryptedData.Length);
        }

        private TArray<FCompressedChunkInfo> DeserializeCompressedChunkInfo(byte[] decryptedData)
        {
            var chunkInfo = new TArray<FCompressedChunkInfo>(() => new FCompressedChunkInfo(Header));

            using (var decryptedReader = new BinaryReader(new MemoryStream(decryptedData)))
            {
                // Get the compressed chunk info from inside the encrypted data
                decryptedReader.BaseStream.Position = Header.CompressedChunkInfoOffset;
                chunkInfo.Deserialize(decryptedReader);
            }
            return chunkInfo;
        }

        private void UncompressAndWrite<T>(T outputStream, byte[] decryptedData, TArray<FCompressedChunkInfo> chunkInfo) where T : Stream
        {
            using (var binaryReader = new BinaryReader(File.OpenRead(FilePath)))
            {
                //Copy original data to fileBuf
                var fileBuf = new byte[binaryReader.BaseStream.Length];
                binaryReader.BaseStream.Position = 0;
                binaryReader.Read(fileBuf, 0, fileBuf.Length);

                outputStream.Write(fileBuf, 0, fileBuf.Length);

                // Write decrypted data
                outputStream.Seek(Header.NameOffset, SeekOrigin.Begin);
                outputStream.Write(decryptedData, 0, decryptedData.Length);

                if (!IsCompresionTypeSupported)
                {
                    return;
                    //throw new InvalidDataException($"Unsupported CompressionFlags: {Header.CompressionFlags}");
                }

                // Decompress compressed chunks
                foreach (var chunk in chunkInfo)
                {
                    binaryReader.BaseStream.Position = chunk.CompressedOffset;
                    var chunkHeader = new FCompressedChunkHeader();
                    chunkHeader.Deserialize(binaryReader);

                    var totalBlockSize = 0;
                    var blocks = new List<FCompressedChunkBlock>();

                    while (totalBlockSize < chunkHeader.Sum.UncompressedSize)
                    {
                        var block = new FCompressedChunkBlock();
                        block.Deserialize(binaryReader);
                        blocks.Add(block);
                        totalBlockSize += block.UncompressedSize;
                    }

                    outputStream.Position = chunk.UncompressedOffset;

                    foreach (var block in blocks)
                    {
                        var compressedData = new byte[block.CompressedSize];
                        binaryReader.Read(compressedData, 0, compressedData.Length);
                        using (var zlibStream = new InflaterInputStream(new MemoryStream(compressedData)))
                        {
                            zlibStream.CopyTo(outputStream);
                        }
                    }
                }
            }
        }
    }
}