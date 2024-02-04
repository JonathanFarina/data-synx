
using System.Security.Cryptography;
using System.Text;

namespace Wckdrzr.DataSynx.Common.Cryptography
{
	public static class Crypto
	{
        private static int saltLengthLimit = 32;

        public static string GetSalt()
        {
            return Convert.ToBase64String(GetSalt(saltLengthLimit));
        }

        private static byte[] GetSalt(int maximumSaltLength)
        {
            var salt = new byte[maximumSaltLength];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetNonZeroBytes(salt);
            }

            return salt;
        }

        public static string EncryptText(string PlainText, string salt)
        {
            byte[] passwordBytes = Convert.FromBase64String(PlainText);
            byte[] saltBytes;

            byte[] resultArray;

            using (SHA256 sha256Hash = SHA256.Create())
            {
                saltBytes = sha256Hash.ComputeHash(Encoding.UTF8.GetBytes(salt));
            }

            using (TripleDES tripleDes = TripleDES.Create())
            {
                tripleDes.Key = saltBytes;
                tripleDes.Mode = CipherMode.ECB;
                tripleDes.Padding = PaddingMode.PKCS7;

                var result = tripleDes.CreateEncryptor();
                resultArray = result.TransformFinalBlock(passwordBytes, 0, passwordBytes.Length);
            }

            return UTF8Encoding.UTF8.GetString(resultArray);

        }

        public static string DecryptText(string CipherText, string salt)
        {
            byte[] passwordBytes = Convert.FromBase64String(CipherText);
            byte[] saltBytes;

            byte[] resultArray;


            using (SHA256 sha256Hash = SHA256.Create())
            {
                saltBytes = sha256Hash.ComputeHash(Encoding.UTF8.GetBytes(salt));
            }

            using (TripleDES tripleDes = TripleDES.Create())
            {
                tripleDes.Key = saltBytes;
                tripleDes.Mode = CipherMode.ECB;
                tripleDes.Padding = PaddingMode.PKCS7;

                var result = tripleDes.CreateDecryptor();
                resultArray = result.TransformFinalBlock(passwordBytes, 0, passwordBytes.Length);
            }

            return UTF8Encoding.UTF8.GetString(resultArray);
        }

        private static readonly Random _rng = new Random();
        private const string _chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        public static string RandomString(int size)
        {
            char[] buffer = new char[size];

            for (int i = 0; i < size; i++)
            {
                buffer[i] = _chars[_rng.Next(_chars.Length)];
            }
            return new string(buffer);
        }
    }
}

