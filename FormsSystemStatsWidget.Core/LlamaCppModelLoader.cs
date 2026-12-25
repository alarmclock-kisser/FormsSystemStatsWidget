using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FormsSystemStatsWidget.Core
{
    /// <summary>
    /// Kind of an ASR/audio model, detected from the model (or folder) name.
    /// Drives the default llama-server flags of the ASR front-end instance.
    /// </summary>
    public enum AsrModelKind
    {
        /// <summary>Not an audio model.</summary>
        None = 0,

        /// <summary>
        /// Pure Whisper-family transducer (whisper, gtts, mtsz, SenseVoice, SenX).
        /// Served best via the OpenAI /v1/audio/transcriptions endpoint.
        /// </summary>
        Whisper = 1,

        /// <summary>
        /// Omni/audio LLM via mtmd (Qwen-Omni, Kimi-Audio, Ultravox, Voxtral, Gemma-4, ...).
        /// Transcribed via chat completions with an audio content part; may need an mmproj.
        /// </summary>
        OmniMtmd = 2,

        /// <summary>
        /// LFM3 audio family (LFM3-Audio, LFM3-Omni). Transcribed via a chat completion
        /// whose prompt is the documented system instruction plus the &lt;__media__&gt;
        /// audio placeholder tag (see the LiquidAI LFM3-Audio-2B model card).
        /// </summary>
        Lfm3 = 3,
    }

    public sealed class LlamaModel
    {
        public string Name { get; init; } = string.Empty;
        public string MultipartTag { get; init; } = string.Empty;
        public bool IsMultipart => !string.IsNullOrEmpty(MultipartTag);
        public string DisplayName => IsMultipart ? $"{Name} (multipart)" : Name;
        public IReadOnlyList<string> ModelFilePaths { get; init; } = Array.Empty<string>();
        public string? MmprojFilePath { get; init; }
        public string? MtpDir { get; init; }
        public string? DSparkDir { get; init; }
        public string? DraftModelFilePath { get; init; }
        public string? DraftSpecType { get; init; }
        public long TotalSizeBytes { get; init; }
        public DateTime CreatedUtc { get; init; }

        /// <summary>ASR kind detected from the model/folder name. None = plain text (or vision) model.</summary>
        public AsrModelKind AsrKind { get; init; } = AsrModelKind.None;

        public bool IsAsrModel => AsrKind != AsrModelKind.None;
    }

    public partial class LlamaCppModelLoader
    {
        public static string GgufModelsDirectory { get; set; } = $@"D:\\Models\GGUF\Others";

        /// <summary>
        /// Regex to filter mmproj (multimodal projector) files so they are never
        /// recognized as main model weights. 'mmproj' substring somewhere in the
        /// file name with a .gguf extension.
        /// </summary>
        [GeneratedRegex(@"(?i)mmproj.*\.gguf$")]
        private static partial Regex MmprojRegex();

        /// <summary>LFM3 audio-family keywords: LFM3-Audio, LFM3-Omni, lfm3-audio.</summary>
        [GeneratedRegex(@"(?i)lfm3[-_. ]?(audio|omni)")]
        private static partial Regex AsrLfm3Regex();

        /// <summary>Omni/audio-LLM keywords (mtmd path): Qwen-Omni, Kimi-Audio, Ultravox, Voxtral.</summary>
        [GeneratedRegex(@"(?i)omni|ultravox|voxtral|kimi[-_. ]?audio")]
        private static partial Regex AsrOmniRegex();

        /// <summary>Pure Whisper-family keywords: whisper, gtts, mtsz, SenseVoice, SenX.</summary>
        [GeneratedRegex(@"(?i)whisper|gtts|mtsz|sense[-_ ]?voice|senx")]
        private static partial Regex AsrWhisperRegex();

        /// <summary>
        /// Gemma-4 audio-family keywords: gemma-4-e2b, gemma-4-e4b, gemma-4-12b.
        /// These are mtmd audio models that need their mmproj file to transcribe audio.
        /// </summary>
        [GeneratedRegex(@"(?i)gemma[-_. ]?4[-_. ]?(e2b|e4b|12b)")]
        private static partial Regex AsrGemmaRegex();

        /// <summary>Generic audio keywords as a last resort (ASR, audio, speech).</summary>
        [GeneratedRegex(@"(?i)\basr\b|\baudio\b|speech")]
        private static partial Regex AsrGenericRegex();

        /// <summary>
        /// Detects the ASR model kind from the model name and/or its root folder name.
        /// LFM3 keywords win over Omni (LFM3-Omni matches both), Omni over Whisper;
        /// Gemma-4 (e2b/e4b/12b) is an mtmd audio family that needs its mmproj;
        /// generic audio keywords default to Whisper.
        /// </summary>
        internal static AsrModelKind DetectAsrKind(string? modelName, string? rootDirName = null)
        {
            string haystack = string.Join(' ', rootDirName ?? string.Empty, modelName ?? string.Empty);
            if (AsrLfm3Regex().IsMatch(haystack))
            {
                return AsrModelKind.Lfm3;
            }

            if (AsrGemmaRegex().IsMatch(haystack))
            {
                return AsrModelKind.OmniMtmd;
            }

            if (AsrOmniRegex().IsMatch(haystack))
            {
                return AsrModelKind.OmniMtmd;
            }

            if (AsrWhisperRegex().IsMatch(haystack))
            {
                return AsrModelKind.Whisper;
            }

            if (AsrGenericRegex().IsMatch(haystack))
            {
                return AsrModelKind.Whisper;
            }

            return AsrModelKind.None;
        }

        /// <summary>
        /// True when the model name and/or root folder marks a Gemma-4 audio variant
        /// (E2B / E4B / 12B). Gemma 4 is a thinking chat model with a native audio
        /// encoder in its mmproj: transcription requests must carry
        /// chat_template_kwargs {"enable_thinking": false} plus a max_tokens cap,
        /// otherwise the reply lands in reasoning_content and "content" stays empty.
        /// </summary>
        public static bool IsGemmaAudioModel(string? modelName, string? rootDirName = null) =>
            AsrGemmaRegex().IsMatch(string.Join(' ', rootDirName ?? string.Empty, modelName ?? string.Empty));

        /// <summary>
        /// Parses a trailing part pattern from a file name (without extension).
        /// Supports "NNN-of-MMM", "partNNN-MMM", and bare "NNN" styles.
        /// Returns (partNumber, totalParts, trailingToken) or null if no pattern.
        /// </summary>
        internal static (int? PartNumber, string? Total, string? Token)? TryParseTrailingPart(string fileName)
        {
            // Find the last separator (before trailing digits)
            int endOfDigits = fileName.Length;
            while (endOfDigits > 0 && char.IsDigit(fileName[endOfDigits - 1])) endOfDigits--;
            if (endOfDigits == 0) return null;
            char sep = fileName[endOfDigits - 1];
            if (sep != '-' && sep != '_' && sep != ' ' && sep != '.') return null;
            string trailing = fileName[endOfDigits..];

            // "partNNN-MMM"
            string before = fileName[..(endOfDigits - 1)];
            var pm = Regex.Match(before, @"part(\d{1,5})$", RegexOptions.IgnoreCase);
            if (pm.Success)
            {
                // Token = "partNNN-MMM" (the full pattern including the total)
                int tokenStart = before.Length - pm.Length;
                string fullToken = fileName[tokenStart..];
                return (int.Parse(pm.Groups[1].Value), trailing, fullToken);
            }

            // "NNN-of-MMM" — trailing is "MMM", look for "NNN-of" before it
            var ofM = Regex.Match(before, @"(\d{1,5})[-_. ]+of[-_. ]?$", RegexOptions.IgnoreCase);
            if (ofM.Success)
            {
                // Token = "NNN-of-MMM" (the full pattern including the total)
                string token = ofM.Value + "-" + trailing;
                // But we need the actual separators. The token should be the part of the
                // file name that is NOT the base name.
                // base = fileName[..(endOfDigits - 1 - ofM.Length)]
                // token = fileName[(endOfDigits - 1 - ofM.Length)..]
                int tokenStart = before.Length - ofM.Length;
                string fullToken = fileName[tokenStart..];
                return (int.Parse(ofM.Groups[1].Value), trailing, fullToken);
            }

            // Bare N (only if it's a reasonable number, not a single digit that's part of a name)
            if (trailing.Length >= 2 && endOfDigits > 4 && Regex.IsMatch(trailing, @"^\d{2,5}$"))
            {
                return (int.Parse(trailing), null, trailing);
            }

            return null;
        }

        public static List<LlamaModel> GetModels()
        {
            if (!Directory.Exists(GgufModelsDirectory))
            {
                return [];
            }

            var models = new List<LlamaModel>();
            var modelRootDirs = Directory.GetDirectories(GgufModelsDirectory);

            foreach (var modelRootDir in modelRootDirs)
            {
                string[] ggufFiles;
                try
                {
                    ggufFiles = Directory.GetFiles(modelRootDir, "*.gguf");
                }
                catch (Exception ex)
                {
                    Logger.Log($"[ModelLoader] Could not list GGUF files in '{modelRootDir}': {ex.Message}");
                    continue;
                }

                if (ggufFiles.Length == 0)
                {
                    continue;
                }

                // Separate mmproj files (multimodal projector) from model weights
                var weightFiles = new List<string>();
                string? mmprojFile = null;
                foreach (var file in ggufFiles)
                {
                    if (MmprojRegex().IsMatch(Path.GetFileName(file)))
                    {
                        mmprojFile = file;
                    }
                    else
                    {
                        weightFiles.Add(file);
                    }
                }

                if (weightFiles.Count == 0)
                {
                    Logger.Log($"[ModelLoader] Root dir '{modelRootDir}' contains only mmproj files, skipping.");
                    continue;
                }

                var model = BuildModelFromRootDir(modelRootDir, weightFiles, mmprojFile);
                if (model != null)
                {
                    models.Add(model);
                }
            }

            // Sort by newest created model file first
            models.Sort((a, b) => b.CreatedUtc.CompareTo(a.CreatedUtc));

            Logger.Log($"Found {models.Count} model(s) in GGUF models directory: {GgufModelsDirectory}");
            return models;
        }

        public static LlamaModel? GetModel(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName)) return null;
            string id = modelName.Trim();
            return GetModels().FirstOrDefault(m =>
                string.Equals(m.Name, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.DisplayName, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetDirectoryName(m.ModelFilePaths[0]), id.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                m.ModelFilePaths.Any(p => string.Equals(p, id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(p), id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileNameWithoutExtension(p), id, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>All models whose name/folder indicates an audio (ASR) model.</summary>
        public static List<LlamaModel> GetAudioModels() => GetModels().Where(m => m.IsAsrModel).ToList();

        /// <summary>All non-audio models (text and vision).</summary>
        public static List<LlamaModel> GetTextModels() => GetModels().Where(m => !m.IsAsrModel).ToList();

        /// <summary>
        /// Builds the llama-server load command for an ASR front-end instance:
        /// per-kind defaults (context size, mmproj auto-attach, full GPU offload) plus
        /// the caller's raw extra arguments appended last so they can override anything.
        /// Multipart models pass the first part to -m, letting llama.cpp load the remaining splits.
        /// Returns null when the model cannot be resolved.
        /// </summary>
        public static string? GetAsrModelLoadCommand(string modelId, int port, string? extraArgs = null)
        {
            var model = GetModel(modelId);
            if (model == null || GetModelLoadError(model) != null)
            {
                return null;
            }

            var sb = new StringBuilder();
            _ = sb.Append("llama-server ");
            _ = sb.Append($"-m \"{model.ModelFilePaths[0]}\" ");
            _ = sb.Append($"--alias \"{model.Name}\" ");
            _ = sb.Append($"--port {port} ");
            _ = sb.Append("-ngl 99 ");
            _ = sb.Append($"-c {(model.AsrKind is AsrModelKind.OmniMtmd or AsrModelKind.Lfm3 ? 8192 : 4096)} ");
            _ = sb.Append("-b 512 ");
            if (model.MmprojFilePath != null)
            {
                _ = sb.Append($"--mmproj \"{model.MmprojFilePath}\" ");
            }

            // Gemma 4 needs its Jinja chat template for audio content parts; recent
            // llama-server builds enable Jinja by default, older ones require the
            // flag - passing it explicitly is safe on both.
            if (IsGemmaAudioModel(model.Name, Path.GetDirectoryName(model.ModelFilePaths[0])))
            {
                _ = sb.Append("--jinja ");
            }

            if (!string.IsNullOrWhiteSpace(extraArgs))
            {
                _ = sb.Append(extraArgs.Trim());
                _ = sb.Append(' ');
            }

            return sb.ToString().Trim();
        }

        // Test seam
        internal static (string? BaseName, List<string> OrderedParts) GroupMultipartFilesForTest(List<string> weightFiles) => GroupMultipartFiles(weightFiles);

        /// <summary>
        /// Returns the part file paths (in numeric order) for a model root dir, or a single
        /// file path for a non-multipart model.
        /// </summary>
        public static List<string> GetModelWeightFiles(string modelRootDir)
        {
            var weightFiles = new List<string>();
            foreach (var file in Directory.GetFiles(modelRootDir, "*.gguf"))
            {
                if (!MmprojRegex().IsMatch(Path.GetFileName(file)))
                {
                    weightFiles.Add(file);
                }
            }

            if (weightFiles.Count == 0)
            {
                return [];
            }

            var (baseName, parts) = GroupMultipartFiles(weightFiles);
            if (baseName != null && parts.Count > 1)
            {
                return parts;
            }

            // Not multipart: return the biggest non-mmproj file
            return [weightFiles.OrderByDescending(f => new FileInfo(f).Length).First()];
        }

        public static string? GetModelMmprojFilePath(string modelFilePathOrName)
        {
            string? rootDir = ResolveModelRootDir(modelFilePathOrName);
            if (rootDir == null || !Directory.Exists(rootDir))
            {
                return null;
            }

            var mmprojFiles = Directory.GetFiles(rootDir, "*.gguf").Where(f => MmprojRegex().IsMatch(Path.GetFileName(f))).ToList();
            if (mmprojFiles.Count == 0)
            {
                Logger.Log($"[ModelLoader] No mmproj file in '{rootDir}'.");
                return null;
            }

            var selected = mmprojFiles.OrderByDescending(f => new FileInfo(f).Length).First();
            Logger.Log($"[ModelLoader] Found mmproj file: {selected}");
            return selected;
        }

        /// <summary>Validate the split filenames llama.cpp discovers automatically from -m.</summary>
        public static string? GetModelLoadError(LlamaModel model)
        {
            if (model.ModelFilePaths.Count == 0) return "No model weights were found.";
            string first = model.ModelFilePaths[0];
            var split = Regex.Match(Path.GetFileName(first), @"^(?<prefix>.+)-(?<part>\d{5})-of-(?<total>\d{5})\.gguf$", RegexOptions.IgnoreCase);
            if (!split.Success)
            {
                return model.IsMultipart
                    ? "This multipart naming scheme was detected, but llama-server cannot automatically load it. Use llama.cpp's standard -00001-of-00002 split filenames."
                    : null;
            }
            int total = int.Parse(split.Groups["total"].Value);
            int part = int.Parse(split.Groups["part"].Value);
            if (part != 1 || total < 1) return "The first GGUF split is missing or has an invalid split number.";
            for (int i = 1; i <= total; i++)
            {
                string path = Path.Combine(Path.GetDirectoryName(first)!, $"{split.Groups["prefix"].Value}-{i:D5}-of-{total:D5}.gguf");
                if (!File.Exists(path)) return $"A required GGUF split is missing: {path}";
            }
            return null;
        }

        /// <summary>
        /// Resolve a model name (as shown in the UI, e.g. "Qwen4-35B-A3B-UD-IQ1_M [Multipart (00001-of-00002)]"),
        /// a part file name (e.g. "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002"), or a full file path
        /// to the model's root directory.
        /// </summary>
        public static string? ResolveModelRootDir(string modelIdOrPartPath)
        {
            if (string.IsNullOrWhiteSpace(modelIdOrPartPath))
            {
                return null;
            }

            string id = modelIdOrPartPath.Trim();

            if (Directory.Exists(id))
            {
                return Path.GetFullPath(id);
            }

            // 1) A full path to an existing file (e.g. a part file from /v1/models)
            if (id.Contains('\\') || id.Contains('/'))
            {
                if (File.Exists(id))
                {
                    return Path.GetDirectoryName(Path.GetFullPath(id));
                }

                // Might be a part file name without the directory - try it inside the models directory
                string candidate = Path.Combine(GgufModelsDirectory, Path.GetFileName(id));
                if (File.Exists(candidate))
                {
                    return Path.GetDirectoryName(Path.GetFullPath(candidate));
                }

                return null;
            }

            // 2) A model name as listed in the UI - strip the [Multipart ...] suffix and look up
            string plainName = id;
            int bracketIndex = id.IndexOf(" [Multipart", StringComparison.Ordinal);
            if (bracketIndex > 0)
            {
                plainName = id[..bracketIndex];
            }

            var model = GetModel(plainName);
            if (model != null)
            {
                return Path.GetDirectoryName(Path.GetFullPath(model.ModelFilePaths[0]));
            }

            // 3) A part file name (e.g. "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002") -
            //    find it directly in the models directory
            string partCandidate = Path.Combine(GgufModelsDirectory, id + ".gguf");
            if (File.Exists(partCandidate))
            {
                return Path.GetDirectoryName(Path.GetFullPath(partCandidate));
            }

            // 4) Last resort: the name might be the base name of a multipart model
            var baseMatch = GetModels().FirstOrDefault(m => m.Name.StartsWith(id, StringComparison.OrdinalIgnoreCase)
                || (m.IsMultipart && m.ModelFilePaths.Any(p => p.Contains(id, StringComparison.OrdinalIgnoreCase))));
            if (baseMatch != null)
            {
                return Path.GetDirectoryName(Path.GetFullPath(baseMatch.ModelFilePaths[0]));
            }

            return null;
        }

        private static LlamaModel? BuildModelFromRootDir(string modelRootDir, List<string> weightFiles, string? mmprojFile)
        {
            string? mtpDir = null;
            string? dSparkDir = null;
            string? draftModel = null;
            string? draftType = null;
            string rootDirName = Path.GetFileName(modelRootDir);
            try
            {
                var subDirs = Directory.GetDirectories(modelRootDir);
                mtpDir = subDirs.FirstOrDefault(d =>
                    d.EndsWith("mtp", StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(d)
                    && Directory.GetFiles(d, "*.gguf").Length > 0);
                dSparkDir = subDirs.FirstOrDefault(d =>
                    d.EndsWith("dspark", StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(d)
                    && Directory.GetFiles(d, "*.gguf").Length > 0);

                // The filename is more specific than the directory: a DSpark GGUF
                // can also live in a directory called "mtp".
                var candidates = subDirs.SelectMany(d => Directory.GetFiles(d, "*.gguf"))
                    .Where(f => !MmprojRegex().IsMatch(Path.GetFileName(f)))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
                draftModel = candidates.FirstOrDefault(f => Path.GetFileName(f).Contains("dspark", StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(f => Path.GetFileName(f).Contains("mtp", StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "dspark", StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "mtp", StringComparison.OrdinalIgnoreCase));
                if (draftModel != null)
                {
                    string fileName = Path.GetFileName(draftModel);
                    string folder = Path.GetFileName(Path.GetDirectoryName(draftModel)) ?? string.Empty;
                    draftType = fileName.Contains("dspark", StringComparison.OrdinalIgnoreCase) ? "draft-dspark"
                        : fileName.Contains("mtp", StringComparison.OrdinalIgnoreCase) ? "draft-mtp"
                        : folder.Equals("dspark", StringComparison.OrdinalIgnoreCase) ? "draft-dspark" : "draft-mtp";
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[ModelLoader] Could not list sub directories in '{modelRootDir}': {ex.Message}");
            }

            if (weightFiles.Count == 1)
            {
                string path = weightFiles[0];
                string name = Path.GetFileNameWithoutExtension(path);
                return new LlamaModel
                {
                    Name = name,
                    ModelFilePaths = [path],
                    MmprojFilePath = mmprojFile,
                    MtpDir = mtpDir,
                    DSparkDir = dSparkDir,
                    DraftModelFilePath = draftModel,
                    DraftSpecType = draftType,
                    TotalSizeBytes = new FileInfo(path).Length,
                    CreatedUtc = new FileInfo(path).CreationTimeUtc,
                    AsrKind = DetectAsrKind(name, rootDirName)
                };
            }

            var (baseName, parts) = GroupMultipartFiles(weightFiles);

            if (parts.Count > 1 && baseName != null)
            {
                string tag = DescribeParts(parts);
                Logger.Log($"[ModelLoader] Multipart model detected in '{modelRootDir}': {baseName} [{tag}] ({parts.Count} part(s))");
                return new LlamaModel
                {
                    Name = baseName,
                    MultipartTag = tag,
                    ModelFilePaths = parts,
                    MmprojFilePath = mmprojFile,
                    MtpDir = mtpDir,
                    DSparkDir = dSparkDir,
                    DraftModelFilePath = draftModel,
                    DraftSpecType = draftType,
                    TotalSizeBytes = parts.Sum(f => new FileInfo(f).Length),
                    CreatedUtc = parts.Select(f => new FileInfo(f).CreationTimeUtc).Max(),
                    AsrKind = DetectAsrKind(baseName, rootDirName)
                };
            }

            // No common base name across multiple weight files: fall back to biggest file
            Logger.Log($"[ModelLoader] Warning: {weightFiles.Count} weight files in '{modelRootDir}' do not form a multipart set, using biggest file only.");
            var biggest = weightFiles.OrderByDescending(f => new FileInfo(f).Length).First();
            string biggestName = Path.GetFileNameWithoutExtension(biggest);
            return new LlamaModel
            {
                Name = biggestName,
                ModelFilePaths = [biggest],
                MmprojFilePath = mmprojFile,
                MtpDir = mtpDir,
                DSparkDir = dSparkDir,
                DraftModelFilePath = draftModel,
                DraftSpecType = draftType,
                TotalSizeBytes = new FileInfo(biggest).Length,
                CreatedUtc = new FileInfo(biggest).CreationTimeUtc,
                AsrKind = DetectAsrKind(biggestName, rootDirName)
            };
        }

        /// <summary>
        /// Rebuilds the display tag for a multipart model from the part file name.
        /// E.g. "00001-of-00002" or "part0001-0002".
        /// </summary>
        private static string DescribeParts(List<string> orderedParts)
        {
            string fileName = Path.GetFileNameWithoutExtension(orderedParts[0]);
            var partInfo = TryParseTrailingPart(fileName);
            if (partInfo == null)
            {
                return orderedParts.Count.ToString();
            }

            // Use the raw token for the display tag (preserves leading zeros)
            // The token is the full pattern like "00001-of-00002" or "part0001-0002"
            string token = partInfo.Value.Token ?? string.Empty;
            // For "NNN-of-MMM" style, extract "NNN-of-MMM" from the token
            var ofM = Regex.Match(token, @"(\d+)-of-(\d+)", RegexOptions.IgnoreCase);
            if (ofM.Success)
            {
                return ofM.Value;
            }
            // For "partNNN-MMM" style, extract "partNNN-MMM"
            var pm = Regex.Match(token, @"part\d+[-_]\d+", RegexOptions.IgnoreCase);
            if (pm.Success)
            {
                return pm.Value;
            }
            // Bare N
            var bareM = Regex.Match(token, @"\d+", RegexOptions.IgnoreCase);
            if (bareM.Success)
            {
                return bareM.Value;
            }
            return orderedParts.Count.ToString();
        }

        /// <summary>
        /// Groups the weight files of a model root dir into (baseName, orderedParts).
        /// A multipart set is recognized when all part files carry a trailing part pattern
        /// (any numbering scheme) and the base names (file name minus the trailing pattern)
        /// are identical. Parts are ordered by their numeric part number.
        /// </summary>
        private static (string? BaseName, List<string> OrderedParts) GroupMultipartFiles(List<string> weightFiles)
        {
            var parsed = new List<(string FileName, int? PartNumber, string? Total, string? Token, string Raw)>();
            foreach (var file in weightFiles)
            {
                string fileName = Path.GetFileNameWithoutExtension(file);
                var partInfo = TryParseTrailingPart(fileName);
                if (partInfo == null)
                {
                    return (null, weightFiles);
                }
                parsed.Add((fileName, partInfo.Value.PartNumber, partInfo.Value.Total, partInfo.Value.Token, file));
            }

            // All parts must share the same base name (file name minus the trailing pattern)
            var baseNames = parsed
                .Select(p =>
                {
                    string token = p.Token ?? string.Empty;
                    string name = p.FileName ?? string.Empty;
                    int idx = name.Length - token.Length;
                    if (idx <= 0) return name;
                    return name[..idx].TrimEnd('-', '_', ' ', '.');
                })
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (baseNames.Count != 1)
            {
                return (null, weightFiles);
            }

            string commonBase = baseNames[0];
            if (string.IsNullOrEmpty(commonBase))
            {
                return (null, weightFiles);
            }

            // Order parts by the numeric part number
            var ordered = parsed
                .OrderBy(p => p.PartNumber ?? int.MaxValue)
                .ThenBy(p => p.FileName, StringComparer.Ordinal)
                .Select(p => p.Raw)
                .ToList();

            return (commonBase, ordered);
        }
    }
}
