namespace FileSystem.Util
{
    /// <summary>
    /// Text helpers written by hand (string.Split, IndexOf, Regex, LINQ etc. are not allowed).
    /// </summary>
    internal static class Text
    {
        public static bool IsWhiteSpace(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n';

        public static bool AreEqual(string a, string b)
        {
            if (a == null || b == null)
            {
                return a == null && b == null;
            }
            if (a.Length != b.Length)
            {
                return false;
            }
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        public static char ToLowerAscii(char c) => c >= 'A' && c <= 'Z' ? (char)(c + ('a' - 'A')) : c;

        public static string ToLowerAscii(string s)
        {
            char[] chars = new char[s.Length];
            for (int i = 0; i < s.Length; i++)
            {
                chars[i] = ToLowerAscii(s[i]);
            }
            return new string(chars);
        }

        public static bool Contains(string s, char c)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == c)
                {
                    return true;
                }
            }
            return false;
        }

        public static string Substring(string s, int start, int length)
        {
            char[] chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                chars[i] = s[start + i];
            }
            return new string(chars);
        }

        public static string PadRight(string s, int width)
        {
            if (s.Length >= width)
            {
                return s;
            }
            char[] chars = new char[width];
            for (int i = 0; i < width; i++)
            {
                chars[i] = i < s.Length ? s[i] : ' ';
            }
            return new string(chars);
        }

        public static bool TryParseInt(string s, out int value)
        {
            value = 0;
            if (s == null || s.Length == 0)
            {
                return false;
            }
            long result = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9')
                {
                    return false;
                }
                result = result * 10 + (c - '0');
                if (result > int.MaxValue)
                {
                    return false;
                }
            }
            value = (int)result;
            return true;
        }

        public static bool IsPathSeparator(char c) => c == '\\' || c == '/';

        /// <summary>Splits a container path such as "\a\b\c.txt" into its components.</summary>
        public static DynamicArray<string> SplitPath(string path)
        {
            DynamicArray<string> parts = new DynamicArray<string>();
            int start = 0;
            for (int i = 0; i <= path.Length; i++)
            {
                if (i == path.Length || IsPathSeparator(path[i]))
                {
                    if (i > start)
                    {
                        parts.Add(Substring(path, start, i - start));
                    }
                    start = i + 1;
                }
            }
            return parts;
        }

        /// <summary>
        /// Splits a command line into words separated by white space.
        /// Double quotes group words that contain spaces: cpin "C:\My files\a.txt" a.txt
        /// </summary>
        public static DynamicArray<string> Tokenize(string line)
        {
            DynamicArray<string> tokens = new DynamicArray<string>();
            char[] buffer = new char[line.Length];
            int length = 0;
            bool inQuotes = false;
            bool hasToken = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    hasToken = true;
                    continue;
                }
                if (!inQuotes && IsWhiteSpace(c))
                {
                    if (hasToken)
                    {
                        tokens.Add(new string(buffer, 0, length));
                        length = 0;
                        hasToken = false;
                    }
                    continue;
                }
                buffer[length++] = c;
                hasToken = true;
            }

            if (inQuotes)
            {
                throw new FsException("Missing closing quote.");
            }
            if (hasToken)
            {
                tokens.Add(new string(buffer, 0, length));
            }
            return tokens;
        }

        /// <summary>Encodes a string as UTF-8 (own implementation).</summary>
        public static byte[] ToUtf8(string s)
        {
            byte[] buffer = new byte[s.Length * 3];
            int length = 0;
            for (int i = 0; i < s.Length; i++)
            {
                int codePoint = s[i];
                if (codePoint >= 0xD800 && codePoint <= 0xDBFF && i + 1 < s.Length
                    && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
                {
                    codePoint = 0x10000 + ((codePoint - 0xD800) << 10) + (s[i + 1] - 0xDC00);
                    i++;
                }

                if (codePoint < 0x80)
                {
                    buffer[length++] = (byte)codePoint;
                }
                else if (codePoint < 0x800)
                {
                    buffer[length++] = (byte)(0xC0 | (codePoint >> 6));
                    buffer[length++] = (byte)(0x80 | (codePoint & 0x3F));
                }
                else if (codePoint < 0x10000)
                {
                    buffer[length++] = (byte)(0xE0 | (codePoint >> 12));
                    buffer[length++] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
                    buffer[length++] = (byte)(0x80 | (codePoint & 0x3F));
                }
                else
                {
                    buffer[length++] = (byte)(0xF0 | (codePoint >> 18));
                    buffer[length++] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
                    buffer[length++] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
                    buffer[length++] = (byte)(0x80 | (codePoint & 0x3F));
                }
            }

            byte[] result = new byte[length];
            Bytes.Copy(buffer, 0, result, 0, length);
            return result;
        }

        /// <summary>Decodes UTF-8 bytes into a string (own implementation).</summary>
        public static string FromUtf8(byte[] bytes, int offset, int count)
        {
            char[] chars = new char[count * 2];
            int length = 0;
            int end = offset + count;
            int i = offset;
            while (i < end)
            {
                int b = bytes[i];
                int codePoint;
                int extra;
                if (b < 0x80) { codePoint = b; extra = 0; }
                else if ((b & 0xE0) == 0xC0) { codePoint = b & 0x1F; extra = 1; }
                else if ((b & 0xF0) == 0xE0) { codePoint = b & 0x0F; extra = 2; }
                else if ((b & 0xF8) == 0xF0) { codePoint = b & 0x07; extra = 3; }
                else { chars[length++] = '?'; i++; continue; }

                if (i + extra >= end && extra > 0)
                {
                    // Truncated multi-byte sequence.
                    chars[length++] = '?';
                    break;
                }

                for (int k = 1; k <= extra; k++)
                {
                    codePoint = (codePoint << 6) | (bytes[i + k] & 0x3F);
                }
                i += extra + 1;

                if (codePoint >= 0x10000)
                {
                    codePoint -= 0x10000;
                    chars[length++] = (char)(0xD800 + (codePoint >> 10));
                    chars[length++] = (char)(0xDC00 + (codePoint & 0x3FF));
                }
                else
                {
                    chars[length++] = (char)codePoint;
                }
            }
            return new string(chars, 0, length);
        }
    }
}
