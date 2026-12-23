using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Microsoft.Build.Logging.StructuredLogger
{
    public class DoubleWritesAnalyzer
    {
        private readonly Dictionary<string, HashSet<string>> fileCopySourcesForDestination = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        public static IEnumerable<KeyValuePair<string, HashSet<string>>> GetDoubleWrites(Build build)
        {
            var analyzer = new DoubleWritesAnalyzer();
            build.VisitAllChildren<Task>(analyzer.AnalyzeTask);
            return analyzer.GetDoubleWrites();
        }

        public IEnumerable<KeyValuePair<string, HashSet<string>>> GetDoubleWrites()
        {
            return fileCopySourcesForDestination.Where(IsDoubleWrite);
        }

        public void AppendDoubleWritesFolder(Build build)
        {
            Folder doubleWrites = null;
            foreach (var bucket in GetDoubleWrites())
            {
                doubleWrites = doubleWrites ?? build.GetOrCreateNodeWithName<Folder>("DoubleWrites");
                var item = new Item { Text = bucket.Key };
                doubleWrites.AddChild(item);
                foreach (var source in bucket.Value)
                {
                    item.AddChild(new Item { Text = source });
                }
            }
        }

        public void AnalyzeTask(Task task)
        {
            if (task is CopyTask copyTask)
            {
                AnalyzeCopyTask(copyTask);
            }
            else if (task is CscTask cscTask && cscTask.CompilationWrites.HasValue)
            {
                AnalyzeCompilationWrites("Csc", cscTask, cscTask.CompilationWrites.Value);
            }
            else if (task is VbcTask vbcTask && vbcTask.CompilationWrites.HasValue)
            {
                AnalyzeCompilationWrites("Vbc", vbcTask, vbcTask.CompilationWrites.Value);
            }
            else if (task is FscTask fscTask && fscTask.CompilationWrites.HasValue)
            {
                AnalyzeCompilationWrites("Fsc", fscTask, fscTask.CompilationWrites.Value);
            }
        }

        private void AnalyzeCopyTask(CopyTask copyTask)
        {
            var projectDirectory = copyTask.GetNearestParent<Project>()?.ProjectDirectory;

            foreach (var copyOperation in copyTask.FileCopyOperations)
            {
                if (copyOperation.Copied)
                {
                    AddWrite(
                        GetFullPath(copyOperation.Source, projectDirectory),
                        GetFullPath(copyOperation.Destination, projectDirectory));
                }
            }
        }

        private void AnalyzeCompilationWrites(string compiler, Task task, CompilationWrites writes)
        {
            var project = task.GetNearestParent<Project>();
            var projectDirectory = project?.ProjectDirectory;

            // WPF compiles a temporary project to the same output before the actual compilation, this is by design
            if (Path.GetFileNameWithoutExtension(project?.ProjectFile)?.EndsWith("_wpftmp", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            // Two compilations can have the same output, so the text has to be different for each task.
            // $index can be used to search for the task.
            var source = $"{compiler} invocation for {writes.AssemblyOrRefAssembly} in {project?.ProjectFile} (${task.Index})";

            process(writes.Assembly);
            process(writes.RefAssembly);
            process(writes.Pdb);
            process(writes.XmlDocumentation);
            process(writes.SourceLink);

            void process(string destination)
            {
                if (!string.IsNullOrEmpty(destination))
                {
                    AddWrite(source, GetFullPath(destination, projectDirectory));
                }
            }
        }

        private void AddWrite(string source, string destination)
        {
            if (!fileCopySourcesForDestination.TryGetValue(destination, out var bucket))
            {
                bucket = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                fileCopySourcesForDestination.Add(destination, bucket);
            }

            bucket.Add(source);
        }

        private static bool IsDoubleWrite(KeyValuePair<string, HashSet<string>> bucket) => bucket.Value.Count > 1;

        private static string GetFullPath(string filePath, string projectDirectory)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return filePath;
            }

            try
            {
                if (!IsRooted(filePath))
                {
                    if (string.IsNullOrEmpty(projectDirectory))
                    {
                        return filePath;
                    }

                    filePath = Path.Combine(projectDirectory, filePath);
                }

                // not Path.GetFullPath, because the log can be from a different OS
                filePath = TextUtilities.NormalizeFilePath(filePath);
            }
            // https://github.com/KirillOsenkov/MSBuildStructuredLog/issues/679
            catch
            {
            }

            return filePath;
        }

        private static bool IsRooted(string filePath)
            => Path.IsPathRooted(filePath) || (filePath.Length > 1 && filePath[1] == ':');
    }
}
