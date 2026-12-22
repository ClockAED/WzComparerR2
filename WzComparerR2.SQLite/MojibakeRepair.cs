using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace WzComparerR2.SQLite
{
    // Some Korean strings in the WZ data were decoded as CP936 (GBK) instead of CP949,
    // leaving Hangul bytes represented as CJK ideographs. Reversing that conversion works
    // for individual runs, but normal Chinese text can also map back to valid Hangul.
    internal static class MojibakeRepair
    {
        private const string ModelResourceName = "WzComparerR2.SQLite.MojibakeRepairModel.txt.gz";
        private const double ConfidenceThreshold = 1.0;

        private static readonly Lazy<Model> SharedModel = new Lazy<Model>(Model.Load);
        private static readonly Encoding Gbk = CreateEncoding(936);
        private static readonly Encoding Cp949 = CreateEncoding(949);
        private static readonly ConcurrentDictionary<string, Candidate> Cache =
            new ConcurrentDictionary<string, Candidate>(StringComparer.Ordinal);

        internal static string Repair(string value)
        {
            if (string.IsNullOrEmpty(value) || !ContainsCjk(value))
            {
                return value;
            }

            List<RunMatch> matches = null;
            RunMatch confident = null;
            int confidentCount = 0;
            int eligibleCount = 0;

            int index = 0;
            while (index < value.Length)
            {
                if (!IsCjk(value[index]))
                {
                    index++;
                    continue;
                }

                int start = index;
                while (index < value.Length && IsCjk(value[index]))
                {
                    index++;
                }

                string run = value.Substring(start, index - start);
                Candidate candidate = GetCandidate(run);
                if (candidate.Replacement == null)
                {
                    continue;
                }

                var match = new RunMatch(start, run.Length, candidate);
                (matches ?? (matches = new List<RunMatch>())).Add(match);
                eligibleCount++;
                if (run.Length >= 2 && candidate.ScoreDelta > ConfidenceThreshold)
                {
                    confident = match;
                    confidentCount++;
                }
            }

            if (confidentCount == 0)
            {
                return value;
            }

            if (confidentCount == 1 && eligibleCount == 1)
            {
                if (confident.Length == 2 && !SharedModel.Value.ValidKorean2.Contains(confident.Candidate.Replacement))
                {
                    return value;
                }
            }

            var builder = new StringBuilder(value.Length + matches.Count * 4);
            int position = 0;
            foreach (RunMatch match in matches)
            {
                builder.Append(value, position, match.Start - position);
                builder.Append(match.Candidate.Replacement);
                position = match.Start + match.Length;
            }
            builder.Append(value, position, value.Length - position);
            return builder.ToString();
        }

        private static Candidate GetCandidate(string run)
        {
            return Cache.GetOrAdd(run, Classify);
        }

        private static Candidate Classify(string run)
        {
            if (!TryReverse(run, out string korean))
            {
                return Candidate.None;
            }

            Model model = SharedModel.Value;
            double chineseScore = model.ScoreChinese(run);
            double koreanScore = model.ScoreKorean(korean);
            return new Candidate(korean, koreanScore - chineseScore);
        }

        private static bool TryReverse(string run, out string korean)
        {
            korean = null;
            try
            {
                byte[] bytes = Gbk.GetBytes(run);
                if (bytes.Length == 0)
                {
                    return false;
                }

                string decoded = Cp949.GetString(bytes);
                if (decoded.Length == 0)
                {
                    return false;
                }

                for (int i = 0; i < decoded.Length; i++)
                {
                    char ch = decoded[i];
                    if (ch < '\uAC00' || ch > '\uD7A3')
                    {
                        return false;
                    }
                }

                korean = decoded;
                return true;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static Encoding CreateEncoding(int codePage)
        {
#if NET6_0_OR_GREATER
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }

        private static bool ContainsCjk(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (IsCjk(value[i]))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsCjk(char ch)
        {
            return ch >= '\u4E00' && ch <= '\u9FFF';
        }

        private sealed class RunMatch
        {
            public RunMatch(int start, int length, Candidate candidate)
            {
                Start = start;
                Length = length;
                Candidate = candidate;
            }

            public int Start { get; }
            public int Length { get; }
            public Candidate Candidate { get; }
        }

        private sealed class Candidate
        {
            public static readonly Candidate None = new Candidate(null, 0.0);

            public Candidate(string replacement, double scoreDelta)
            {
                Replacement = replacement;
                ScoreDelta = scoreDelta;
            }

            public string Replacement { get; }
            public double ScoreDelta { get; }
        }

        private sealed class Model
        {
            private const double UnknownCharPenalty = 2.0;

            private readonly Dictionary<char, double> zhCharScores;
            private readonly Dictionary<string, double> zhWordScores;
            private readonly Dictionary<char, double> koSyllableScores;
            private readonly double zhUnknownScore;
            private readonly double koUnknownScore;

            private Model(Dictionary<char, long> zhCharCounts, Dictionary<string, long> zhWordCounts,
                Dictionary<char, long> koSyllableCounts, HashSet<string> validKorean2)
            {
                zhCharScores = new Dictionary<char, double>(zhCharCounts.Count);
                zhWordScores = new Dictionary<string, double>(zhWordCounts.Count, StringComparer.Ordinal);
                koSyllableScores = new Dictionary<char, double>(koSyllableCounts.Count);
                ValidKorean2 = validKorean2;

                long zhCharTotal = 0;
                foreach (long count in zhCharCounts.Values)
                {
                    zhCharTotal += count;
                }
                double zhCharTotalLog = Math.Log(zhCharTotal + 1.0);
                foreach (KeyValuePair<char, long> pair in zhCharCounts)
                {
                    zhCharScores[pair.Key] = Math.Log(pair.Value + 0.01) - zhCharTotalLog;
                }
                zhUnknownScore = Math.Log(0.01) - zhCharTotalLog - UnknownCharPenalty;

                long zhWordTotal = 0;
                foreach (long count in zhWordCounts.Values)
                {
                    zhWordTotal += count;
                }
                double zhWordTotalLog = Math.Log(zhWordTotal);
                foreach (KeyValuePair<string, long> pair in zhWordCounts)
                {
                    zhWordScores[pair.Key] = Math.Log(pair.Value) - zhWordTotalLog;
                }

                long koSyllableTotal = 0;
                foreach (long count in koSyllableCounts.Values)
                {
                    koSyllableTotal += count;
                }
                double koSyllableTotalLog = Math.Log(koSyllableTotal + 1.0);
                foreach (KeyValuePair<char, long> pair in koSyllableCounts)
                {
                    koSyllableScores[pair.Key] = Math.Log(pair.Value + 0.01) - koSyllableTotalLog;
                }
                koUnknownScore = Math.Log(0.01) - koSyllableTotalLog - UnknownCharPenalty;
            }

            public HashSet<string> ValidKorean2 { get; }

            internal static Model Load()
            {
                var zhCharCounts = new Dictionary<char, long>();
                var zhWordCounts = new Dictionary<string, long>(StringComparer.Ordinal);
                var koSyllableCounts = new Dictionary<char, long>();
                var validKorean2 = new HashSet<string>(StringComparer.Ordinal);

                using Stream resource = typeof(Model).Assembly.GetManifestResourceStream(ModelResourceName);
                if (resource == null)
                {
                    throw new InvalidOperationException("Missing embedded mojibake repair model: " + ModelResourceName);
                }
                using var gzip = new GZipStream(resource, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip, Encoding.UTF8);

                string section = null;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    if (line[0] == '#')
                    {
                        section = line;
                        continue;
                    }

                    switch (section)
                    {
                        case "#ZHCHARS":
                            ParseCharCount(line, zhCharCounts);
                            break;
                        case "#ZHWORDS":
                            ParseWordCount(line, zhWordCounts);
                            break;
                        case "#KOSYL":
                            ParseCharCount(line, koSyllableCounts);
                            break;
                        case "#KOVALID2":
                            validKorean2.Add(line);
                            break;
                    }
                }

                return new Model(zhCharCounts, zhWordCounts, koSyllableCounts, validKorean2);
            }

            public double ScoreChinese(string run)
            {
                int length = run.Length;
                var dp = new double[length + 1];
                for (int i = 1; i <= length; i++)
                {
                    dp[i] = double.NegativeInfinity;
                }

                for (int i = 0; i < length; i++)
                {
                    if (double.IsNegativeInfinity(dp[i]))
                    {
                        continue;
                    }

                    double charScore = zhCharScores.TryGetValue(run[i], out double score) ? score : zhUnknownScore;
                    if (dp[i] + charScore > dp[i + 1])
                    {
                        dp[i + 1] = dp[i] + charScore;
                    }

                    int maxLength = Math.Min(10, length - i);
                    for (int len = 2; len <= maxLength; len++)
                    {
                        if (zhWordScores.TryGetValue(run.Substring(i, len), out double wordScore)
                            && dp[i] + wordScore > dp[i + len])
                        {
                            dp[i + len] = dp[i] + wordScore;
                        }
                    }
                }

                return dp[length] / length;
            }

            public double ScoreKorean(string run)
            {
                double total = 0.0;
                for (int i = 0; i < run.Length; i++)
                {
                    total += koSyllableScores.TryGetValue(run[i], out double score) ? score : koUnknownScore;
                }
                return total / run.Length;
            }

            private static void ParseCharCount(string line, Dictionary<char, long> counts)
            {
                int tab = line.IndexOf('\t');
                if (tab != 1)
                {
                    return;
                }
                counts[line[0]] = ParseCount(line, tab);
            }

            private static void ParseWordCount(string line, Dictionary<string, long> counts)
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0)
                {
                    return;
                }
                counts[line.Substring(0, tab)] = ParseCount(line, tab);
            }

            private static long ParseCount(string line, int tab)
            {
                long count;
                return long.TryParse(line.Substring(tab + 1), out count) ? count : 1;
            }
        }
    }
}
