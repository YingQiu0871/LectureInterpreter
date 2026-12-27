using System.IO;
using System.Text;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.utils
{
    // The full record of one lecture: section summaries, each followed by the original text and its translation.
    // Shown in the history and saved as a Markdown file in the folder chosen in the settings.
    public static class LectureDocument
    {
        public static string DefaultSaveFolder => Path.Combine(DocumentsFolder(), "课堂同传助手");

        // Linux reports the home folder when the user has no Documents folder configured: use ~/Documents then.
        private static string DocumentsFolder()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!OperatingSystem.IsWindows() && !string.IsNullOrEmpty(home) &&
                (string.IsNullOrEmpty(documents) || documents == home))
                return Path.Combine(home, "Documents");
            return documents;
        }

        public static string SaveFolder
        {
            get
            {
                string folder = Translator.Setting?.Lecture.SaveFolder ?? string.Empty;
                return string.IsNullOrWhiteSpace(folder) ? DefaultSaveFolder : folder;
            }
        }

        // The sections as the history page lists them (the notes a model adds stripped from the translations).
        // Read on another thread: a long class has thousands of sentences, and the page should not hang for them.
        public static Task<List<LectureSectionView>> BuildForDisplay(LectureRecord lecture) => Task.Run(async () =>
        {
            var sections = await Build(lecture);
            foreach (var line in sections.SelectMany(section => section.Lines))
                line.TranslatedText = CleanTranslation(line.TranslatedText);
            return sections;
        });

        public static async Task<List<LectureSectionView>> Build(LectureRecord lecture)
        {
            long last = await LectureStore.EffectiveLastHistoryId(lecture);
            var lines = (await SectionLogger.LoadHistoryRange(lecture.FirstHistoryId, last))
                .Where(line => !string.IsNullOrWhiteSpace(line.SourceText))
                .ToList();
            var paragraphs = await SectionLogger.LoadParagraphs(lecture.FirstHistoryId, last);
            var sections = await SectionLogger.LoadSectionsInRange(lecture.FirstHistoryId, last);
            lines = MergeParagraphs(lines, paragraphs, fadeUnrefined: false);

            var views = new List<LectureSectionView>();
            int index = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                var section = sections[i];
                // Sentences said before the first summarized section (rare) go into it as well.
                var sectionLines = new List<HistoryLine>();
                while (index < lines.Count && lines[index].Id <= section.LastHistoryId)
                    sectionLines.Add(lines[index++]);
                views.Add(new LectureSectionView
                {
                    Header = $"{i + 1}. {section.TimeRange}",
                    Title = section.Title,
                    Summary = section.Body,
                    Lines = sectionLines,
                });
            }
            if (index < lines.Count)
            {
                var rest = lines.Skip(index).ToList();
                views.Add(new LectureSectionView
                {
                    Header = sections.Count == 0
                        ? $"{rest[0].Time:HH:mm}–{rest[^1].Time:HH:mm}"
                        : $"{sections.Count + 1}. {rest[0].Time:HH:mm}–{rest[^1].Time:HH:mm}",
                    Title = sections.Count == 0 ? "全文（没有小节总结）" : "（还没有总结）",
                    Lines = rest,
                });
            }
            return views;
        }

        // Fallback paragraphs join sentences with spaces; Chinese is read without those spaces.
        // The separator is chosen at each boundary, so a mixed batch does not glue English fragments.
        public static string JoinSentences(IEnumerable<string> parts)
        {
            var texts = parts.Select(part => (part ?? string.Empty).Trim()).Where(part => part.Length > 0).ToList();
            if (texts.Count == 0)
                return string.Empty;
            var joined = new StringBuilder(texts[0]);
            for (int i = 1; i < texts.Count; i++)
            {
                string previous = texts[i - 1];
                string next = texts[i];
                if (!TextUtil.isCJChar(previous[^1]) || !TextUtil.isCJChar(next[0]))
                    joined.Append(' ');
                joined.Append(next);
            }
            return joined.ToString();
        }

        // Refined paragraphs replace the sentences they cover; the sentences after them are kept as they came in
        // (drawn fainter on the caption page while refinement is on, since they will be replaced shortly).
        public static List<HistoryLine> MergeParagraphs(List<HistoryLine> lines, List<ParagraphEntry> paragraphs,
            bool fadeUnrefined)
        {
            if (paragraphs.Count == 0 && !fadeUnrefined)
                return lines;

            var merged = new List<HistoryLine>();
            int p = 0;
            foreach (var line in lines)
            {
                while (p < paragraphs.Count && paragraphs[p].LastHistoryId < line.Id)
                    p++;
                if (p < paragraphs.Count && line.Id >= paragraphs[p].FirstHistoryId)
                {
                    // The first sentence of a paragraph stands for the whole paragraph.
                    if (line.Id == paragraphs[p].FirstHistoryId || merged.Count == 0 ||
                        merged[^1].Id < paragraphs[p].FirstHistoryId)
                    {
                        var covered = lines.Where(item =>
                            item.Id >= paragraphs[p].FirstHistoryId && item.Id <= paragraphs[p].LastHistoryId).ToList();
                        string source = paragraphs[p].Source;
                        string translation = paragraphs[p].Translation;
                        // Older fallback paragraphs were stored with spaces between Chinese sentences.
                        if (covered.Count > 0 &&
                            source == string.Join(" ", covered.Select(item => item.SourceText)))
                            source = JoinSentences(covered.Select(item => item.SourceText));
                        var cleaned = covered.Select(item => CleanTranslation(item.TranslatedText))
                            .Where(text => text.Length > 0).ToList();
                        if (covered.Count > 0 &&
                            translation == string.Join(" ", cleaned))
                            translation = JoinSentences(cleaned);
                        merged.Add(new HistoryLine
                        {
                            Id = line.Id,
                            Time = paragraphs[p].Time,
                            SourceText = source,
                            TranslatedText = translation,
                        });
                    }
                    continue;
                }
                merged.Add(new HistoryLine
                {
                    Id = line.Id,
                    Time = line.Time,
                    SourceText = line.SourceText,
                    TranslatedText = line.TranslatedText,
                    Opacity = fadeUnrefined ? 0.6 : 1.0,
                });
            }
            return merged;
        }

        // What was stored as the translation of a sentence, without the notices in front of it (the time it took).
        // A failed translation is stored as its error message and a sentence heard while translation was paused
        // as "N/A": neither is a translation. The error is looked for first: "[ERROR] " is a notice in front as well.
        public static string CleanTranslation(string text)
        {
            text = (text ?? string.Empty).Trim();
            if (text == "N/A" || text.Contains("[ERROR]") || text.Contains("[WARNING]"))
                return string.Empty;
            return RegexPatterns.NoticePrefix().Replace(text, string.Empty).Trim();
        }

        public static async Task<string> ToMarkdown(LectureRecord lecture)
        {
            var sections = await Build(lecture);
            var sb = new StringBuilder();
            sb.AppendLine($"# {lecture.Name}");
            sb.AppendLine();
            string end = lecture.EndTime is DateTime endTime ? $"–{endTime:HH:mm}" : string.Empty;
            sb.AppendLine($"课程：{lecture.CourseName}　时间：{lecture.StartTime:yyyy-MM-dd HH:mm}{end}");
            sb.AppendLine();

            if (sections.Any(section => !string.IsNullOrWhiteSpace(section.Summary)))
            {
                sb.AppendLine("## 小节总结");
                sb.AppendLine();
                foreach (var section in sections)
                {
                    sb.AppendLine($"### {section.Header} {section.Title}");
                    sb.AppendLine();
                    if (!string.IsNullOrWhiteSpace(section.Summary))
                    {
                        sb.AppendLine(section.Summary);
                        sb.AppendLine();
                    }
                }
            }

            sb.AppendLine(Translator.Setting?.Lecture.OriginalOnly == true ? "## 原文" : "## 原文与译文");
            sb.AppendLine();
            foreach (var section in sections)
            {
                sb.AppendLine($"### {section.Header} {section.Title}");
                sb.AppendLine();
                foreach (var line in section.Lines)
                {
                    sb.AppendLine($"`{line.Time:HH:mm:ss}` {line.SourceText}");
                    string translated = CleanTranslation(line.TranslatedText);
                    if (!string.IsNullOrEmpty(translated))
                    {
                        sb.AppendLine();
                        sb.AppendLine($"> {translated}");
                        sb.AppendLine();
                    }
                }
            }
            return sb.ToString();
        }

        // Linux/macOS NAME_MAX is 255 bytes. Notes add " 笔记初稿.md"; a duplicate lecture name also
        // adds " (2)" to the stem, and that notes file still has to fit.
        private const int FileNameByteLimit = 255;
        private const string NotesFileSuffix = " 笔记初稿.md";
        private const string CollisionSuffix = " (2)";
        private static readonly int LectureStemByteLimit =
            FileNameByteLimit
            - Encoding.UTF8.GetByteCount(NotesFileSuffix)
            - Encoding.UTF8.GetByteCount(CollisionSuffix);

        private static string TruncateUtf8(string text, int maxBytes)
        {
            while (text.Length > 0 && Encoding.UTF8.GetByteCount(text) > maxBytes)
                text = text[..^(char.IsLowSurrogate(text[^1]) ? 2 : 1)];
            return text;
        }

        private static string SafeFileName(string name, int? maxBytes = null)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            if (cleaned.Length > 100)
                cleaned = cleaned[..100];
            // Linux and macOS limit a file name in bytes (255 on ext4), and a Chinese character takes three: leave
            // room for " (2).md" and " 笔记初稿.md". A folder name has no suffix and may use all 255, so
            // that courses keep the folders they have.
            if (!OperatingSystem.IsWindows())
                cleaned = TruncateUtf8(cleaned, maxBytes ?? LectureStemByteLimit);
            return cleaned.Length == 0 ? "未命名" : cleaned;
        }

        private static string LectureFileStem(string lectureName, string collision)
        {
            string stem = SafeFileName(lectureName);
            if (OperatingSystem.IsWindows() || collision.Length == 0)
                return stem;
            // " (10)" is longer than the reserved " (2)": shrink this copy so its notes draft still fits.
            int maxStem = FileNameByteLimit - Encoding.UTF8.GetByteCount(collision + NotesFileSuffix);
            stem = TruncateUtf8(stem, maxStem);
            return stem.Length == 0 ? "未命名" : stem;
        }

        private static string DestinationPath(LectureRecord lecture)
        {
            string folder = Path.Combine(SaveFolder, SafeFileName(lecture.CourseName, FileNameByteLimit));
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, LectureFileStem(lecture.Name, string.Empty) + ".md");
            for (int n = 2; File.Exists(path) &&
                            !string.Equals(path, lecture.FilePath, StringComparison.OrdinalIgnoreCase); n++)
                path = Path.Combine(folder, $"{LectureFileStem(lecture.Name, $" ({n})")} ({n}).md");
            return path;
        }

        // The Markdown already on disk, if it is there. Opening a location or renaming must not rewrite it.
        public static bool ExistingFile(LectureRecord lecture, out string path)
        {
            path = lecture.FilePath ?? string.Empty;
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        // Generate from the library only when the file is missing.
        public static async Task<string> EnsureSaved(LectureRecord lecture)
        {
            if (ExistingFile(lecture, out string path))
                return path;
            return await Save(lecture);
        }

        // After a rename or a move: keep an existing file (under the new name), generate only when it is missing.
        public static async Task<string> RelocateExisting(LectureRecord lecture)
        {
            if (!ExistingFile(lecture, out string oldPath))
                return await Save(lecture);

            string path = DestinationPath(lecture);
            if (string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase))
                return oldPath;

            string oldDraft = LectureNotes.DraftPath(lecture);
            File.Move(oldPath, path);
            await LectureStore.SetFilePath(lecture.Id, path);
            lecture.FilePath = path;
            try
            {
                string draft = LectureNotes.DraftPath(lecture);
                if (File.Exists(oldDraft) && !File.Exists(draft))
                    File.Move(oldDraft, draft);
            }
            catch (Exception)
            {
                // Best effort: the draft stays where it was.
            }
            return path;
        }

        // Removes the saved transcript of a deleted lecture and its notes draft. Only files inside the save folder
        // are touched. Returns how many files were left where they are.
        public static int DeleteSavedFiles(LectureRecord lecture)
        {
            if (string.IsNullOrWhiteSpace(lecture.FilePath))
                return 0;
            int left = 0;
            try
            {
                string root = Path.GetFullPath(SaveFolder).TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string path = Path.GetFullPath(lecture.FilePath);
                // Linux paths that differ only by case are different folders. macOS follows the volume in use.
                var comparison = SavePathComparison(SaveFolder);
                if (!path.StartsWith(root, comparison))
                    return 1;
                foreach (string file in new[] { path, LectureNotes.DraftPath(lecture) })
                {
                    try
                    {
                        if (File.Exists(file))
                            File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        left++;
                    }
                }
            }
            catch (Exception)
            {
                // A recorded path that cannot even be read as one: whatever is there stays.
                left++;
            }
            return left;
        }

        // Windows paths ignore case. Linux filesystems are case-sensitive. macOS is usually case-insensitive,
        // but a volume can be either, so the volume that holds the save folder decides.
        private static StringComparison SavePathComparison(string saveFolder)
        {
            if (OperatingSystem.IsWindows())
                return StringComparison.OrdinalIgnoreCase;
            if (OperatingSystem.IsLinux())
                return StringComparison.Ordinal;
            return FolderIgnoresCase(saveFolder) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        private static bool FolderIgnoresCase(string folder)
        {
            string? probe = null;
            try
            {
                string probeDir = Path.GetFullPath(folder);
                while (!Directory.Exists(probeDir))
                {
                    string? parent = Path.GetDirectoryName(probeDir);
                    if (string.IsNullOrEmpty(parent) || parent == probeDir)
                    {
                        probeDir = Path.GetTempPath();
                        break;
                    }
                    probeDir = parent;
                }

                string token = "LctCase" + Guid.NewGuid().ToString("N");
                probe = Path.Combine(probeDir, token);
                File.WriteAllText(probe, string.Empty);
                string flipped = Path.Combine(probeDir, token.ToLowerInvariant());
                return !string.Equals(probe, flipped, StringComparison.Ordinal) && File.Exists(flipped);
            }
            catch (Exception)
            {
                // Without a probe, compare case-sensitively so a differently cased folder is left alone.
                return false;
            }
            finally
            {
                try
                {
                    if (probe != null && File.Exists(probe))
                        File.Delete(probe);
                }
                catch (Exception)
                {
                }
            }
        }

        // Writes <save folder>\<course>\<lecture name>.md (replacing this lecture's earlier file) and returns its path.
        public static async Task<string> Save(LectureRecord lecture)
        {
            string path = DestinationPath(lecture);

            string markdown = await ToMarkdown(lecture);
            await AtomicFile.WriteAllTextAsync(path, markdown, new UTF8Encoding(false));

            string? oldPath = string.IsNullOrEmpty(lecture.FilePath) ||
                              string.Equals(path, lecture.FilePath, StringComparison.OrdinalIgnoreCase)
                ? null
                : lecture.FilePath;
            string oldDraft = LectureNotes.DraftPath(lecture);
            await LectureStore.SetFilePath(lecture.Id, path);
            lecture.FilePath = path;
            if (oldPath == null)
                return path;

            // Renamed or moved to another course: the file under the old name goes, and the notes draft that was
            // written next to it comes along (it is found by the name of the transcript).
            try
            {
                File.Delete(oldPath);
            }
            catch (Exception)
            {
                // Best effort: the old file may already be gone or in use; the new file is saved either way.
            }
            try
            {
                string draft = LectureNotes.DraftPath(lecture);
                if (File.Exists(oldDraft) && !File.Exists(draft))
                    File.Move(oldDraft, draft);
            }
            catch (Exception)
            {
                // Best effort: the draft stays where it was.
            }
            return path;
        }
    }
}
