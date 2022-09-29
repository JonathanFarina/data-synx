using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DataSynx
{
    public class SyncEngine
    {
        private readonly long chunckLength = 4000000; //4MB ish

        public SyncEngine()
        {
        }

        public void SyncFile(string filename)
        {
            GetChunks(filename);
        }

        private Dictionary<string,byte[]> GetChunks(string filename)
        {
            Dictionary<string, byte[]> chunks = new Dictionary<string, byte[]>();

            using (FileStream fsSource = new FileStream(filename, FileMode.Open, FileAccess.Read))
            {
                long readSize = 0;

                int bytesRead = 0;
                int totalBytesRead=0;

                while (totalBytesRead < fsSource.Length)
                {
                    if (fsSource.Length < chunckLength)
                    {
                        readSize = fsSource.Length;
                    }
                    else
                    {
                        readSize = chunckLength;
                    }

                    byte[] bytes = new byte[readSize];
                    while (bytesRead < readSize)
                    {
                        int n = fsSource.Read(bytes, 0, (int)readSize);

                        if (n == 0)
                            break;

                        bytesRead += n;
                    }
                    totalBytesRead+=bytesRead;
                    bytesRead = 0;

                    chunks.Add(GetSha256Hash(bytes), bytes);
                }
            }
            return chunks;
        }

        private string GetSha256Hash(byte[] input)
        {
            byte[] data;

            using (SHA256 mySHA256 = SHA256.Create())
            {
                data = mySHA256.ComputeHash(input);
            }

            StringBuilder sBuilder = new StringBuilder();

            for (int i = 0; i < data.Length; i++)
            {
                sBuilder.Append(data[i].ToString("x2"));
            }

            return sBuilder.ToString();
        }

    }
}

