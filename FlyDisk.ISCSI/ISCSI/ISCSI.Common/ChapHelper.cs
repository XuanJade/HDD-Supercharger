/* FlyDisk 增量（W8.4）：RFC 3720 单向 CHAP（算法 5 = MD5）公共助手。
 *
 * 本文件为 FlyDisk 新增，随 FlyDisk.ISCSI 以 LGPL-3.0-or-later 发布。
 * CHAP 计算采用 RFC 1994 / RFC 3720 §11.1.4：
 *   Response = MD5(1 字节 CHAP_I || CHAP secret 字节 || CHAP challenge 字节)
 * CHAP_A=5 表示 CHAP with MD5（RFC 3720 §11.1.4）。
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ISCSI
{
    public static class ChapHelper
    {
        /// <summary>CHAP with MD5 的算法标识（RFC 3720 §11.1.4）。</summary>
        public const int ChapAlgorithmMd5 = 5;

        /// <summary>目标端生成的 challenge 最小字节数（128 位随机数）。</summary>
        public const int MinimumChallengeLength = 16;

        /// <summary>RFC 3720 §11.1.4：C / R 的二进制长度不得超过 1024 字节。</summary>
        public const int MaximumBinaryValueLength = 1024;

        /// <summary>生成 CHAP_I（0..255 的单字节标识符）。</summary>
        public static byte CreateIdentifier()
        {
            return RandomNumberGenerator.GetBytes(1)[0];
        }

        /// <summary>生成 16 字节（128 位）随机 challenge。</summary>
        public static byte[] CreateChallenge()
        {
            return RandomNumberGenerator.GetBytes(MinimumChallengeLength);
        }

        /// <summary>按 RFC 3720 §11.1.4 计算 CHAP 响应：MD5(1 字节 CHAP_I || secret 字节 || challenge 字节)。</summary>
        public static byte[] ComputeResponse(byte identifier, byte[] challenge, string secret)
        {
            if (secret == null)
            {
                throw new ArgumentNullException(nameof(secret));
            }
            byte[] secretBytes = Encoding.UTF8.GetBytes(secret);
            try
            {
                return ComputeResponse(identifier, challenge, secretBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }

        /// <summary>按 RFC 3720 §11.1.4 计算 CHAP 响应（secret 为原始字节）。</summary>
        public static byte[] ComputeResponse(byte identifier, byte[] challenge, byte[] secretBytes)
        {
            if (challenge == null)
            {
                throw new ArgumentNullException(nameof(challenge));
            }
            if (secretBytes == null)
            {
                throw new ArgumentNullException(nameof(secretBytes));
            }
            byte[] input = new byte[1 + secretBytes.Length + challenge.Length];
            input[0] = identifier;
            Buffer.BlockCopy(secretBytes, 0, input, 1, secretBytes.Length);
            Buffer.BlockCopy(challenge, 0, input, 1 + secretBytes.Length, challenge.Length);
            try
            {
                return MD5.HashData(input);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(input);
            }
        }

        /// <summary>格式化为 RFC 3720 §5.1 的 hex-constant（0x + 小写十六进制）。</summary>
        public static string ToHexConstant(byte[] value)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            return "0x" + Convert.ToHexString(value).ToLowerInvariant();
        }

        /// <summary>
        /// 解析 hex-constant（如 0x1a2b...）。大小写不敏感；容忍缺少 0x/0X 前缀；
        /// 奇数位十六进制按 RFC 3720 §5.1 的高位补 0 规则处理。
        /// </summary>
        public static bool TryParseHexConstant(string value, out byte[] bytes)
        {
            bytes = null;
            if (String.IsNullOrEmpty(value))
            {
                return false;
            }
            string text = value.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(2);
            }
            if (text.Length == 0)
            {
                return false;
            }
            if ((text.Length & 1) != 0)
            {
                text = "0" + text;
            }
            if (text.Length / 2 > MaximumBinaryValueLength)
            {
                return false;
            }
            for (int index = 0; index < text.Length; index++)
            {
                char c = text[index];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }
            try
            {
                bytes = Convert.FromHexString(text);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>解析单个 CHAP 算法编号（十进制或 0x 十六进制，0..255）。</summary>
        public static bool TryParseChapAlgorithm(string value, out int algorithm)
        {
            return TryParseNumberInByteRange(value, out algorithm);
        }

        /// <summary>解析 CHAP_A 的算法列表（逗号分隔，如 "5,3,0"）。</summary>
        public static bool TryParseChapAlgorithmList(string value, out List<int> algorithms)
        {
            algorithms = new List<int>();
            if (String.IsNullOrEmpty(value))
            {
                return false;
            }
            string[] tokens = value.Split(',');
            foreach (string token in tokens)
            {
                string trimmed = token.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                int algorithm;
                if (!TryParseNumberInByteRange(trimmed, out algorithm))
                {
                    algorithms.Clear();
                    return false;
                }
                algorithms.Add(algorithm);
            }
            return algorithms.Count > 0;
        }

        /// <summary>判断 CHAP_A 列表是否包含指定算法（列表按偏好排序，目标只选自己支持的）。</summary>
        public static bool OffersChapAlgorithm(string algorithmList, int algorithm)
        {
            List<int> algorithms;
            if (!TryParseChapAlgorithmList(algorithmList, out algorithms))
            {
                return false;
            }
            return algorithms.Contains(algorithm);
        }

        /// <summary>解析 CHAP_I（0..255 的数值，十进制或 0x 十六进制）。</summary>
        public static bool TryParseChapIdentifier(string value, out byte identifier)
        {
            identifier = 0;
            int parsed;
            if (!TryParseNumberInByteRange(value, out parsed))
            {
                return false;
            }
            identifier = (byte)parsed;
            return true;
        }

        /// <summary>判断 AuthMethod 列表是否包含指定方法（大小写不敏感，如 "KRB5,CHAP,None"）。</summary>
        public static bool ContainsAuthMethod(string authMethodList, string method)
        {
            if (String.IsNullOrEmpty(authMethodList) || String.IsNullOrEmpty(method))
            {
                return false;
            }
            string[] values = authMethodList.Split(',');
            foreach (string value in values)
            {
                if (String.Equals(value.Trim(), method, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>常量时间比较两个字节序列（空引用返回 false，不泄露内容）。</summary>
        public static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null)
            {
                return false;
            }
            return CryptographicOperations.FixedTimeEquals(left, right);
        }

        private static bool TryParseNumberInByteRange(string value, out int parsed)
        {
            parsed = 0;
            if (String.IsNullOrEmpty(value))
            {
                return false;
            }
            string text = value.Trim();
            bool success;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                success = int.TryParse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed);
            }
            else
            {
                success = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out parsed);
            }
            if (!success || parsed < 0 || parsed > 255)
            {
                parsed = 0;
                return false;
            }
            return true;
        }
    }
}
