using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DataSynx_Client.Cache
{
    public sealed class Cryptography
    {

        private static Cryptography instance = null;
        private static readonly object padlock = new object();

        Cryptography()
        {
        }

        public static Cryptography Instance
        {
            get
            {
                lock (padlock)
                {
                    if (instance == null)
                    {
                        instance = new Cryptography();
                    }
                    return instance;
                }
            }
        }
    
        public enum EncodingType
        {
            Base64,
            Hex
        }

        public enum HashMethod
        {
            MD5,
            SHA246
        }

        public string GetFileHash(string filePath, HashMethod hashMethod, EncodingType encodingType)
        {
                 
            byte[] byteStream;

            if (hashMethod == HashMethod.MD5)
            {
                using (MD5 md5 = System.Security.Cryptography.MD5.Create())
                {
                    using (FileStream fileStream = File.OpenRead(filePath))
                        byteStream = md5.ComputeHash(fileStream);
                }
            }
            else
            { 
                using (SHA256 sha256 = System.Security.Cryptography.SHA256.Create())
                {
                    using (FileStream fileStream = File.OpenRead(filePath))
                        byteStream = sha256.ComputeHash(fileStream);
                }
            }

            if (encodingType == EncodingType.Base64)
                return Convert.ToBase64String(byteStream);
            else
                return BitConverter.ToString(byteStream).Replace("-", "");

        }

        public string GetStringHash(string value, HashMethod hashMethod, EncodingType encodingType)
        {

            byte[] byteStream;

            if (hashMethod == HashMethod.MD5)
            {
                using (MD5 md5 = System.Security.Cryptography.MD5.Create())
                {
                    byteStream = md5.ComputeHash(new UTF8Encoding().GetBytes(value));
                }
            }
            else
            {
                using (SHA256 sha256 = System.Security.Cryptography.SHA256.Create())
                {
                    byteStream = sha256.ComputeHash(new UTF8Encoding().GetBytes(value));
                }
            }

            if (encodingType == EncodingType.Base64)
                return Convert.ToBase64String(byteStream);
            else
                return BitConverter.ToString(byteStream).Replace("-", "");

        }
    }
}
