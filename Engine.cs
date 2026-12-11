using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FolderDiffCopy
{
    internal static class Paths
    {
        public static string Normalize(string path)
        {
            string normalized;
            TryNormalize(path, out normalized);
            return normalized;
        }

        // Cleans up typed or picked text into a full path. Returns false when the text is not
        // a usable path (for example it has characters like | or < in it); normalized is then
        // the trimmed text as typed. A bare drive such as "C:" means the root of that drive.
        public static bool TryNormalize(string path, out string normalized)
        {
            normalized = "";
            if (path == null) return true;
            path = path.Trim().Trim('"').Trim();
            if (path.Length == 0) return true;
            if (path.Length == 2 && path[1] == ':' && char.IsLetter(path[0]))
                path = path + "\\";
            bool valid = true;
            try
            {
                path = Path.GetFullPath(path);
            }
            catch (PathTooLongException)
            {
            }
            catch (ArgumentException)
            {
                valid = false;
            }
            catch (NotSupportedException)
            {
                valid = false;
            }
            catch (System.Security.SecurityException)
            {
                valid = false;
            }
            catch (IOException)
            {
            }
            if (path.Length > 3)
                path = path.TrimEnd('\\');
            normalized = path;
            return valid;
        }

        public static bool Exists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return Native.DirExists(Native.ToExtended(path));
        }

        public static bool Same(string a, string b)
        {
            return string.Equals(WithSlash(a), WithSlash(b), StringComparison.OrdinalIgnoreCase);
        }

        public static bool OneInsideTheOther(string a, string b)
        {
            string left = WithSlash(a);
            string right = WithSlash(b);
            if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return false;
            return right.StartsWith(left, StringComparison.OrdinalIgnoreCase)
                || left.StartsWith(right, StringComparison.OrdinalIgnoreCase);
        }

        // True when the two folders are the same folder or one is inside the other. Checks the
        // text first (with any \\?\ prefix removed), then the real location on disk, so a
        // junction, symbolic link, subst drive, or mapped drive that points into the other
        // folder is caught too. A folder that does not exist yet is checked through its
        // nearest existing parent.
        public static bool Overlap(string a, string b)
        {
            string left = Native.Pretty(a);
            string right = Native.Pretty(b);
            if (Same(left, right) || OneInsideTheOther(left, right)) return true;
            string realLeft = Native.RealPath(left);
            string realRight = Native.RealPath(right);
            if (realLeft == null || realRight == null) return false;
            return Same(realLeft, realRight) || OneInsideTheOther(realLeft, realRight);
        }

        public static bool IsDriveRoot(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string trimmed = path.TrimEnd('\\');
            if (trimmed.Length == 2 && trimmed[1] == ':') return true;
            if (trimmed.StartsWith(@"\\"))
            {
                string rest = trimmed.Substring(2);
                int slash = rest.IndexOf('\\');
                if (slash > 0 && rest.IndexOf('\\', slash + 1) < 0) return true;
            }
            return false;
        }

        static string WithSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (path.EndsWith("\\")) return path;
            return path + "\\";
        }
    }

    internal sealed class FileJob
    {
        public const int Waiting = 0;
        public const int Copying = 1;
        public const int Done = 2;
        public const int Failed = 3;

        public string RelativePath;
        public string SourcePath;
        public string DestPath;
        public long Size;
        public long Copied;
        public volatile int State;
        public string Error;
        public int Way;
        internal int Slot = -1;
        internal string PhoneSource;
        internal long PhoneTime;
        internal PhoneTree PhoneDest;
        internal PhoneTree PhoneFrom;
        internal IShellItem PhoneLive;

        public bool OnPhone
        {
            get { return PhoneSource != null || PhoneDest != null; }
        }

        public string DisplayPath
        {
            get
            {
                if (Way == 2) return "B → A  " + RelativePath;
                if (Way == 1) return "A → B  " + RelativePath;
                return RelativePath ?? "";
            }
        }
    }

    internal struct FileMeta
    {
        public long Size;
        public long WriteTime;
    }

    internal sealed class ScanStatus
    {
        public volatile bool Cancel;
        public volatile int FilesA;
        public volatile int FilesB;
        public volatile int Links;
        public volatile int Unreadable;
        public string FirstProblem;

        // Folders whose listing failed or stopped part way, per side. Files the other side
        // has there are not copied in, since the scan may have missed a newer copy.
        readonly object incompleteGate = new object();
        readonly HashSet<string> incompleteA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> incompleteB = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void MarkIncomplete(bool sideA, string relDir)
        {
            lock (incompleteGate) (sideA ? incompleteA : incompleteB).Add(relDir ?? "");
        }

        // True when the folder holding rel, or any folder above it, was not fully read.
        public bool IsIncomplete(bool sideA, string rel)
        {
            lock (incompleteGate)
            {
                HashSet<string> set = sideA ? incompleteA : incompleteB;
                if (set.Count == 0) return false;
                if (set.Contains("")) return true;
                if (string.IsNullOrEmpty(rel)) return false;
                int cut = rel.LastIndexOf('\\');
                while (cut > 0)
                {
                    string parent = rel.Substring(0, cut);
                    if (set.Contains(parent)) return true;
                    cut = parent.LastIndexOf('\\');
                }
                return false;
            }
        }
    }

    internal sealed class CompareResult
    {
        public List<FileJob> Jobs = new List<FileJob>();
        public int Unchanged;
        public int DirsCreated;
        public int DirCreateFailed;
        public int LinksSkipped;
        public int Unreadable;
        public string FirstProblem;
        public bool Cancelled;
        public int LeftoversRemoved;
    }

    internal static class Diff
    {
        const long TwoSeconds = 20000000L;
        const long OneHour = 36000000000L;

        public static CompareResult Compare(string folderA, string folderB, ScanStatus status)
        {
            return Compare(folderA, folderB, status, true, false);
        }

        public static CompareResult Compare(string folderA, string folderB, ScanStatus status, bool writeFolders)
        {
            return Compare(folderA, folderB, status, writeFolders, false);
        }

        public static CompareResult Compare(string folderA, string folderB, ScanStatus status, bool writeFolders, bool bothWays)
        {
            return Compare(folderA, folderB, status, writeFolders, bothWays, true);
        }

        public static CompareResult Compare(string folderA, string folderB, ScanStatus status, bool writeFolders, bool bothWays, bool daylightSavingFix)
        {
            if (status == null) status = new ScanStatus();
            folderA = Paths.Normalize(folderA);
            folderB = Paths.Normalize(folderB);
            if (folderA.Length == 0 || folderB.Length == 0)
                throw new InvalidOperationException("Choose Folder A and Folder B.");
            if (!Paths.Exists(folderA))
                throw new InvalidOperationException("Folder A does not exist.");
            if (writeFolders && !Paths.Exists(folderB))
                throw new InvalidOperationException("Folder B does not exist.");
            if (Paths.Overlap(folderA, folderB))
                throw new InvalidOperationException("Pick two folders that do not contain each other.");

            CompareResult result = new CompareResult();
            var filesA = new Dictionary<string, FileMeta>(StringComparer.OrdinalIgnoreCase);
            var filesB = new Dictionary<string, FileMeta>(StringComparer.OrdinalIgnoreCase);
            var dirsB = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirsA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Paths.Exists(folderB))
            {
                ScanTree(folderB, dirsB, false, status, delegate(string rel, FileMeta meta)
                {
                    filesB[rel] = meta;
                });
            }
            if (status.Cancel)
            {
                result.Cancelled = true;
                return result;
            }

            ScanTree(folderA, dirsA, true, status, delegate(string rel, FileMeta meta)
            {
                if (!filesA.ContainsKey(rel)) filesA[rel] = meta;
            });
            if (status.Cancel)
            {
                result.Cancelled = true;
                return result;
            }

            // Unfinished copies from an earlier run that was cut off are never copied.
            List<string> leftoversB = TakeLeftovers(filesB, filesA);
            List<string> leftoversA = TakeLeftovers(filesA, filesB);

            foreach (KeyValuePair<string, FileMeta> pair in filesA)
            {
                if (status.Cancel)
                {
                    result.Cancelled = true;
                    return result;
                }
                string rel = pair.Key;
                FileMeta meta = pair.Value;
                FileMeta other;
                bool exists = filesB.TryGetValue(rel, out other);
                if (exists && other.Size == meta.Size && !TimesDiffer(meta.WriteTime, other.WriteTime, daylightSavingFix))
                {
                    result.Unchanged++;
                    continue;
                }
                if (bothWays && exists && other.WriteTime > meta.WriteTime)
                    result.Jobs.Add(MakeJob(folderB, folderA, rel, other.Size, dirsA, filesA, true, true));
                else
                    result.Jobs.Add(MakeJob(folderA, folderB, rel, meta.Size, dirsB, filesB, false, bothWays));
            }
            if (bothWays)
            {
                foreach (KeyValuePair<string, FileMeta> pair in filesB)
                {
                    if (status.Cancel)
                    {
                        result.Cancelled = true;
                        return result;
                    }
                    if (filesA.ContainsKey(pair.Key)) continue;
                    result.Jobs.Add(MakeJob(folderB, folderA, pair.Key, pair.Value.Size, dirsA, filesA, true, true));
                }
            }
            if (status.Cancel)
            {
                result.Cancelled = true;
                return result;
            }

            HoldBackIncomplete(result.Jobs, status);

            if (writeFolders)
            {
                result.LeftoversRemoved += RemoveLeftovers(folderB, leftoversB);
                if (bothWays) result.LeftoversRemoved += RemoveLeftovers(folderA, leftoversA);
            }

            result.Jobs.Sort(delegate(FileJob x, FileJob y)
            {
                return string.Compare(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase);
            });

            if (writeFolders)
            {
                CreateMissingDirs(dirsA, dirsB, filesB, folderB, status, result, "Folder B has a file where Folder A has a folder: ");
                if (result.Cancelled) return result;
                if (bothWays)
                {
                    CreateMissingDirs(dirsB, dirsA, filesA, folderA, status, result, "Folder A has a file where Folder B has a folder: ");
                    if (result.Cancelled) return result;
                }
            }

            result.LinksSkipped = status.Links;
            result.Unreadable = status.Unreadable;
            if (result.FirstProblem == null) result.FirstProblem = status.FirstProblem;
            return result;
        }

        static FileJob MakeJob(string fromRoot, string toRoot, string rel, long size, HashSet<string> destDirs, Dictionary<string, FileMeta> destFiles, bool toA, bool labelWay)
        {
            FileJob job = new FileJob();
            job.RelativePath = rel;
            job.SourcePath = Native.ToExtended(Join(fromRoot, rel));
            job.DestPath = Native.ToExtended(Join(toRoot, rel));
            job.Size = size;
            job.State = FileJob.Waiting;
            if (labelWay) job.Way = toA ? 2 : 1;
            if (destDirs.Contains(rel) || ParentIsFile(rel, destFiles))
            {
                job.State = FileJob.Failed;
                string destName = toA ? "Folder A" : "Folder B";
                job.Error = destDirs.Contains(rel)
                    ? destName + " has a folder with this name."
                    : destName + " has a file in the way of this path.";
            }
            return job;
        }

        // A file is not copied into a folder whose listing failed or stopped part way: the
        // scan may have missed a newer copy there, and copying would replace it.
        internal static void HoldBackIncomplete(List<FileJob> jobs, ScanStatus status)
        {
            if (jobs == null || status == null) return;
            foreach (FileJob job in jobs)
            {
                if (job.State == FileJob.Failed) continue;
                bool toA = job.Way == 2;
                if (!status.IsIncomplete(toA, job.RelativePath)) continue;
                job.State = FileJob.Failed;
                job.Error = (toA ? "Folder A" : "Folder B")
                    + " could not be fully read here, so this file was not copied in case it would replace a newer one.";
            }
        }

        static void CreateMissingDirs(HashSet<string> sourceDirs, HashSet<string> destDirs, Dictionary<string, FileMeta> destFiles, string destRoot, ScanStatus status, CompareResult result, string blockedMessage)
        {
            foreach (string dir in sourceDirs)
            {
                if (status.Cancel)
                {
                    result.Cancelled = true;
                    return;
                }
                if (destDirs.Contains(dir)) continue;
                if (destFiles.ContainsKey(dir))
                {
                    result.DirCreateFailed++;
                    if (result.FirstProblem == null)
                        result.FirstProblem = blockedMessage + dir;
                    continue;
                }
                try
                {
                    Native.EnsureDirectory(Native.ToExtended(Join(destRoot, dir)));
                    result.DirsCreated++;
                }
                catch (Exception ex)
                {
                    result.DirCreateFailed++;
                    if (result.FirstProblem == null) result.FirstProblem = ex.Message;
                }
            }
        }

        public const string TempSuffix = ".fdc-partial";

        // The temporary name a copy is written under until it is complete.
        public static string TempPathFor(string destPath)
        {
            int cut = destPath.LastIndexOf('\\');
            string name = destPath.Substring(cut + 1);
            if (name.Length + TempSuffix.Length <= MaxNameLength)
                return destPath + TempSuffix;
            // A name this long would pass the file system's 255 character limit with the
            // suffix added, so the temporary name keeps the start of the name and a short
            // hash of the whole name instead.
            string hash = ShortHash(name);
            int keep = MaxNameLength - TempSuffix.Length - hash.Length - 1;
            return destPath.Substring(0, cut + 1) + name.Substring(0, keep) + "~" + hash + TempSuffix;
        }

        const int MaxNameLength = 255;

        static string ShortHash(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text.ToUpperInvariant())
            {
                hash ^= c;
                hash *= 16777619;
            }
            return hash.ToString("x8");
        }

        // An unfinished copy left by an earlier run is named exactly "<name>.fdc-partial". It
        // only counts as one when the other folder has a file called "<name>" at the same place
        // (the file that was being copied), that file is at least as large as the leftover, and
        // the other folder has no "<name>.fdc-partial" of its own there. Anything else,
        // including a file of the user's own that happens to end in .fdc-partial, is a normal
        // file. Matching entries are taken out of files and returned.
        static List<string> TakeLeftovers(Dictionary<string, FileMeta> files, Dictionary<string, FileMeta> otherSide)
        {
            var found = new List<string>();
            foreach (KeyValuePair<string, FileMeta> pair in files)
            {
                if (IsLeftover(pair.Key, pair.Value, otherSide)) found.Add(pair.Key);
            }
            foreach (string rel in found)
                files.Remove(rel);
            return found;
        }

        internal static bool IsLeftover(string rel, FileMeta meta, Dictionary<string, FileMeta> otherSide)
        {
            if (rel == null || rel.Length <= TempSuffix.Length) return false;
            if (!rel.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)) return false;
            string original = rel.Substring(0, rel.Length - TempSuffix.Length);
            if (original.EndsWith("\\")) return false;
            if (otherSide.ContainsKey(rel)) return false;
            FileMeta source;
            if (!otherSide.TryGetValue(original, out source)
                && !FindLongNameSource(rel, otherSide, out source))
                return false;
            return meta.Size <= source.Size;
        }

        // A temporary name for a very long file name is shortened (see TempPathFor), so its
        // original is found by working the temporary name out for each candidate.
        static bool FindLongNameSource(string rel, Dictionary<string, FileMeta> otherSide, out FileMeta source)
        {
            source = new FileMeta();
            string name = rel.Substring(rel.LastIndexOf('\\') + 1);
            if (name.Length != MaxNameLength) return false;
            foreach (KeyValuePair<string, FileMeta> pair in otherSide)
            {
                if (pair.Key.Length < MaxNameLength - TempSuffix.Length) continue;
                if (string.Equals(TempPathFor(pair.Key), rel, StringComparison.OrdinalIgnoreCase))
                {
                    source = pair.Value;
                    return true;
                }
            }
            return false;
        }

        static int RemoveLeftovers(string root, List<string> leftovers)
        {
            int removed = 0;
            foreach (string rel in leftovers)
            {
                string full = Native.ToExtended(Join(root, rel));
                Native.DeleteQuiet(full);
                if (!Native.FileExists(full)) removed++;
            }
            return removed;
        }

        static bool TimesDiffer(long a, long b, bool daylightSavingFix)
        {
            long delta = a > b ? a - b : b - a;
            // FAT stores modified times in 2 second steps. Closer than that counts as the same time.
            if (delta <= TwoSeconds) return false;
            // With Daylight Savings error fix on, a same-sized file whose times are
            // within 2 seconds of one hour is still the same file (camera clock or
            // daylight saving changes).
            if (!daylightSavingFix) return true;
            long pastHour = delta > OneHour ? delta - OneHour : OneHour - delta;
            return pastHour > TwoSeconds;
        }

        static bool ParentIsFile(string rel, Dictionary<string, FileMeta> files)
        {
            int cut = rel.LastIndexOf('\\');
            while (cut > 0)
            {
                string parent = rel.Substring(0, cut);
                if (files.ContainsKey(parent)) return true;
                cut = parent.LastIndexOf('\\');
            }
            return false;
        }

        internal static string Join(string root, string rel)
        {
            if (root.EndsWith("\\")) return root + rel;
            return root + "\\" + rel;
        }

        internal static void ScanTree(string root, HashSet<string> dirs, bool countAsA, ScanStatus status, Action<string, FileMeta> onFile)
        {
            var stack = new Stack<string>();
            stack.Push("");
            while (stack.Count > 0)
            {
                if (status.Cancel) return;
                string relDir = stack.Pop();
                string full = relDir.Length == 0 ? root : Join(root, relDir);
                string spec = Native.ToExtended(full).TrimEnd('\\') + "\\*";
                FindData data;
                SafeFindHandle find = Native.FindFirst(spec, out data);
                if (find == null || find.IsInvalid)
                {
                    int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    if (find != null) find.Dispose();
                    if (relDir.Length == 0 && (err == 2 || err == 3))
                        throw new DirectoryNotFoundException("The folder does not exist: " + root);
                    NoteProblem(status, err);
                    status.MarkIncomplete(countAsA, relDir);
                    continue;
                }
                try
                {
                    for (;;)
                    {
                        if (status.Cancel) return;
                        string name = data.FileName;
                        if (!string.IsNullOrEmpty(name) && name != "." && name != "..")
                        {
                            bool isDir = (data.Attributes & 0x10) != 0;
                            string rel = relDir.Length == 0 ? name : relDir + "\\" + name;
                            if (IsLink(data.Attributes, data.Reserved0))
                            {
                                status.Links++;
                            }
                            else if (isDir)
                            {
                                dirs.Add(rel);
                                stack.Push(rel);
                            }
                            else
                            {
                                FileMeta meta = new FileMeta();
                                meta.Size = ((long)data.SizeHigh << 32) | data.SizeLow;
                                meta.WriteTime = data.Written.ToLong();
                                if (countAsA) status.FilesA++;
                                else status.FilesB++;
                                onFile(rel, meta);
                            }
                        }
                        if (!Native.FindNext(find, out data))
                        {
                            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                            if (err != 0 && err != 18)
                            {
                                NoteProblem(status, err);
                                status.MarkIncomplete(countAsA, relDir);
                            }
                            break;
                        }
                    }
                }
                finally
                {
                    find.Dispose();
                }
            }
        }

        // Symbolic links, junctions and other reparse points that point somewhere else
        // ("name surrogates") are skipped. Other reparse points, such as deduplicated,
        // compressed or cloud-synced files, are ordinary files and folders and are copied.
        internal static bool IsLink(uint attributes, uint reparseTag)
        {
            if ((attributes & 0x400) == 0) return false;
            return (reparseTag & 0x20000000) != 0;
        }

        static void NoteProblem(ScanStatus status, int err)
        {
            status.Unreadable++;
            if (status.FirstProblem == null && err != 0)
                status.FirstProblem = new System.ComponentModel.Win32Exception(err).Message;
        }
    }

    internal enum CopyOutcome
    {
        Success,
        Failed,
        Cancelled
    }

    internal sealed partial class CopySession
    {
        readonly object gate = new object();
        readonly ConcurrentQueue<int> doneTicks = new ConcurrentQueue<int>();
        List<FileJob> order = new List<FileJob>();
        List<FileJob> waiting = new List<FileJob>();
        readonly List<FileJob> active = new List<FileJob>();
        readonly List<FileJob> failed = new List<FileJob>();
        int waitStart;
        int running;
        int desired = 1;
        int peak;
        int completedFiles;
        int totalJobs;
        int shown;
        int[] bit = new int[1];
        long totalBytes;
        long copiedBytes;
        volatile bool cancel;
        volatile bool started;

        public volatile bool IsFinished;
        public volatile bool WasCancelled;
        public int TestPauseMs;

        public int PeakActive
        {
            get { lock (gate) return peak; }
        }

        public int WaitingCount
        {
            get { lock (gate) return Math.Max(0, waiting.Count - waitStart); }
        }

        public int Count
        {
            get { lock (gate) return DisplayCount(); }
        }

        public void SetJobs(List<FileJob> jobs)
        {
            long bytes = 0;
            var queue = new List<FileJob>();
            var broken = new List<FileJob>();
            int total = 0;
            bool phone = false;
            if (jobs != null)
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    FileJob job = jobs[i];
                    total++;
                    if (job.State == FileJob.Failed)
                    {
                        broken.Add(job);
                    }
                    else
                    {
                        job.State = FileJob.Waiting;
                        queue.Add(job);
                        bytes += job.Size;
                    }
                    if (job.OnPhone) phone = true;
                }
            }
            lock (gate)
            {
                waiting = queue;
                failed.Clear();
                failed.AddRange(broken);
                active.Clear();
                order = jobs == null ? new List<FileJob>() : new List<FileJob>(jobs);
                BuildIndex();
                waitStart = 0;
                totalJobs = total;
                OneAtATime = phone;
                completedFiles = 0;
                peak = 0;
                running = 0;
            }
            Interlocked.Exchange(ref totalBytes, bytes);
            Interlocked.Exchange(ref copiedBytes, 0);
        }

        public void Start(int parallelism)
        {
            if (parallelism < 1) parallelism = 1;
            if (parallelism > 32) parallelism = 32;
            if (OneAtATime) parallelism = 1;
            EnsureThreads(parallelism);
            lock (gate)
            {
                desired = parallelism;
                started = true;
                if (waitStart >= waiting.Count)
                {
                    IsFinished = true;
                    return;
                }
            }
            Pump();
        }

        public void SetParallelism(int parallelism)
        {
            if (parallelism < 1) parallelism = 1;
            if (parallelism > 32) parallelism = 32;
            if (OneAtATime) parallelism = 1;
            EnsureThreads(parallelism);
            bool pump = false;
            lock (gate)
            {
                desired = parallelism;
                pump = started && !IsFinished && !cancel;
            }
            if (pump) Pump();
        }

        // Copies run on the thread pool, which only adds threads past the processor count
        // slowly. Raise its floor so a high parallelization starts all its copies at once.
        static void EnsureThreads(int parallelism)
        {
            int workers;
            int io;
            ThreadPool.GetMinThreads(out workers, out io);
            int want = parallelism + 2;
            if (workers < want) ThreadPool.SetMinThreads(want, io);
        }

        public void Cancel()
        {
            WasCancelled = true;
            cancel = true;
        }

        public void ReadTotals(out long total, out long copied, out int completed, out int remaining, out int failedCount, out int jobs)
        {
            total = Interlocked.Read(ref totalBytes);
            copied = Interlocked.Read(ref copiedBytes);
            lock (gate)
            {
                completed = completedFiles;
                failedCount = failed.Count;
                remaining = DisplayCount();
                jobs = totalJobs;
            }
        }

        public int DrainTicks(List<int> dest)
        {
            int n = 0;
            int tick;
            while (doneTicks.TryDequeue(out tick))
            {
                dest.Add(tick);
                n++;
            }
            return n;
        }

        public int Snapshot(int start, FileJob[] buffer)
        {
            lock (gate)
            {
                if (start < 0) start = 0;
                for (int i = 0; i < buffer.Length; i++)
                {
                    int index = start + i;
                    buffer[i] = index >= 0 && index < shown ? order[FindShown(index)] : null;
                }
                return shown;
            }
        }

        public FileJob Get(int index)
        {
            lock (gate) return GetUnlocked(index);
        }

        public int IndexOf(FileJob job)
        {
            if (job == null) return -1;
            lock (gate) return IndexOfUnlocked(job);
        }

        internal void ApplyVisibility()
        {
            lock (gate)
            {
                BuildIndex();
                for (int i = 0; i < order.Count; i++)
                {
                    if (order[i].State == FileJob.Done)
                        HideUnlocked(order[i]);
                }
            }
        }

        int DisplayCount()
        {
            return shown;
        }

        FileJob GetUnlocked(int index)
        {
            if (index < 0 || index >= shown) return null;
            return order[FindShown(index)];
        }

        int IndexOfUnlocked(FileJob job)
        {
            if (job == null) return -1;
            int slot = job.Slot;
            if (slot < 0 || slot >= order.Count) return -1;
            if (!object.ReferenceEquals(order[slot], job)) return -1;
            if (SumTo(slot + 1) == SumTo(slot)) return -1;
            return SumTo(slot);
        }

        void BuildIndex()
        {
            int n = order.Count;
            bit = new int[n + 1];
            shown = 0;
            for (int i = 0; i < n; i++)
            {
                order[i].Slot = i;
                AddBit(i + 1, 1);
                shown++;
            }
        }

        void HideUnlocked(FileJob job)
        {
            if (job == null) return;
            int slot = job.Slot;
            if (slot < 0 || slot >= order.Count) return;
            if (!object.ReferenceEquals(order[slot], job)) return;
            if (SumTo(slot + 1) == SumTo(slot)) return;
            AddBit(slot + 1, -1);
            shown--;
        }

        void AddBit(int index, int delta)
        {
            int n = bit.Length - 1;
            while (index <= n)
            {
                bit[index] += delta;
                index += index & -index;
            }
        }

        int SumTo(int index)
        {
            int sum = 0;
            while (index > 0)
            {
                sum += bit[index];
                index -= index & -index;
            }
            return sum;
        }

        int FindShown(int index)
        {
            int target = index + 1;
            int n = bit.Length - 1;
            int step = 1;
            while (step <= n / 2) step <<= 1;
            int at = 0;
            for (; step != 0; step >>= 1)
            {
                int next = at + step;
                if (next <= n && bit[next] < target)
                {
                    at = next;
                    target -= bit[next];
                }
            }
            return at;
        }

        void Pump()
        {
            var start = new List<FileJob>();
            lock (gate)
            {
                if (cancel || IsFinished) return;
                while (running < desired && waitStart < waiting.Count)
                {
                    FileJob job = waiting[waitStart];
                    waitStart++;
                    job.State = FileJob.Copying;
                    active.Add(job);
                    running++;
                    if (running > peak) peak = running;
                    start.Add(job);
                }
            }
            for (int i = 0; i < start.Count; i++)
                Launch(start[i]);
        }

        void CopyCallback(object state)
        {
            FileJob job = (FileJob)state;
            CopyOutcome outcome;
            try
            {
                outcome = CopyOne(job);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                outcome = CopyOutcome.Failed;
            }
            OnJobDone(job, outcome);
        }

        void OnJobDone(FileJob job, CopyOutcome outcome)
        {
            bool pump = false;
            lock (gate)
            {
                active.Remove(job);
                running--;
                if (outcome == CopyOutcome.Success)
                {
                    job.State = FileJob.Done;
                    HideUnlocked(job);
                    completedFiles++;
                    doneTicks.Enqueue(Environment.TickCount);
                }
                else if (outcome == CopyOutcome.Cancelled)
                {
                    job.State = FileJob.Waiting;
                    job.Error = null;
                    waiting.Insert(waitStart, job);
                }
                else
                {
                    job.State = FileJob.Failed;
                    if (string.IsNullOrEmpty(job.Error))
                        job.Error = "Could not copy this file.";
                    failed.Add(job);
                }

                if (running == 0 && (cancel || waitStart >= waiting.Count))
                    IsFinished = true;
                else
                    pump = !cancel && !IsFinished && waitStart < waiting.Count && running < desired;
            }
            if (pump) Pump();
        }

        CopyOutcome CopyOne(FileJob job)
        {
            if (job.OnPhone) return CopyPhone(job);
            if (cancel) return CopyOutcome.Cancelled;
            string temp = Diff.TempPathFor(job.DestPath);
            bool committed = false;
            OpenedRead source = null;
            FileStream output = null;
            try
            {
                Native.EnsureDirectory(Native.Parent(temp));
                if (cancel) return CopyOutcome.Cancelled;
                source = Native.OpenForRead(job.SourcePath);
                if (source.Size >= 0 && source.Size != job.Size)
                {
                    Interlocked.Add(ref totalBytes, source.Size - job.Size);
                    job.Size = source.Size;
                }
                // Leftovers from earlier runs were already removed by the compare, so a file
                // that is still sitting under the temporary name belongs to the user. Write
                // under a different temporary name instead of overwriting it.
                if (Native.FileExists(temp))
                    temp = Diff.TempPathFor(job.DestPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8));
                output = Native.OpenForWrite(temp);
                byte[] buffer = new byte[256 * 1024];
                long written = 0;
                while (true)
                {
                    if (cancel) return CopyOutcome.Cancelled;
                    int n = source.Stream.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;
                    output.Write(buffer, 0, n);
                    written += n;
                    Interlocked.Exchange(ref job.Copied, written);
                    Interlocked.Add(ref copiedBytes, n);
                    int pause = TestPauseMs;
                    if (pause > 0) Thread.Sleep(pause);
                }
                if (cancel) return CopyOutcome.Cancelled;
                // Write out the last buffered bytes first, so setting the times is the final
                // change to the file and no later write can move its modified time. Flush to
                // the disk itself too, so a power cut or a pulled drive after the rename can't
                // leave an unfinished file under the real name.
                output.Flush(true);
                if (!Native.ApplyTimes(output.SafeFileHandle, source.Created, source.Accessed, source.Written))
                    throw new IOException("Could not keep the modified time of " + job.RelativePath + ".");
                output.Dispose();
                output = null;
                source.Dispose();
                source = null;
                Native.MoveReplace(temp, job.DestPath);
                committed = true;
                try { Native.CopyAttributes(job.SourcePath, job.DestPath); }
                catch { }
                return CopyOutcome.Success;
            }
            catch (Exception ex)
            {
                if (string.IsNullOrEmpty(job.Error))
                    job.Error = ex.Message;
                return cancel ? CopyOutcome.Cancelled : CopyOutcome.Failed;
            }
            finally
            {
                try { if (output != null) output.Dispose(); }
                catch { }
                try { if (source != null) source.Dispose(); }
                catch { }
                if (!committed)
                {
                    long partial = Interlocked.Exchange(ref job.Copied, 0);
                    if (partial != 0)
                        Interlocked.Add(ref copiedBytes, -partial);
                    Native.DeleteQuiet(temp);
                }
            }
        }
    }

    internal static class CopyPlan
    {
        public const int PathOrder = 0;
        public const int LargeWithSmall = 1;
        public const int SmallestFirst = 2;
        public const int LargestFirst = 3;

        public static void Arrange(List<FileJob> jobs, int order, int width)
        {
            if (jobs == null || jobs.Count < 2) return;
            if (order == LargeWithSmall)
                Interleave(jobs, width);
            else if (order == SmallestFirst)
                SortBySize(jobs, true);
            else if (order == LargestFirst)
                SortBySize(jobs, false);
            else
                SortByPath(jobs);
        }

        public static void SortByPath(List<FileJob> jobs)
        {
            jobs.Sort(delegate(FileJob x, FileJob y)
            {
                return string.Compare(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase);
            });
        }

        static void SortBySize(List<FileJob> jobs, bool smallestFirst)
        {
            jobs.Sort(delegate(FileJob x, FileJob y)
            {
                int size = smallestFirst ? x.Size.CompareTo(y.Size) : y.Size.CompareTo(x.Size);
                if (size != 0) return size;
                return string.Compare(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase);
            });
        }

        static void Interleave(List<FileJob> jobs, int width)
        {
            if (width < 2) width = 2;
            var bySize = new List<FileJob>(jobs);
            bySize.Sort(delegate(FileJob x, FileJob y)
            {
                int size = y.Size.CompareTo(x.Size);
                if (size != 0) return size;
                return string.Compare(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase);
            });
            jobs.Clear();
            int large = 0;
            int small = bySize.Count - 1;
            while (large <= small)
            {
                jobs.Add(bySize[large]);
                large++;
                int extras = width - 1;
                for (int n = 0; n < extras && small >= large; n++)
                {
                    jobs.Add(bySize[small]);
                    small--;
                }
            }
        }
    }
}
