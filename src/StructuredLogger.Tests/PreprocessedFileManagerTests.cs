using System.IO;
using Microsoft.Build.Logging.StructuredLogger;
using Xunit;

namespace StructuredLogger.Tests
{
    public class PreprocessedFileManagerTests
    {
        [Fact]
        public void PreprocessImmediatelyAfterCreatingManager()
        {
            Strings.Initialize();

            var projectFile = TestUtilities.GetTestFile("preprocess.proj");
            var importedFile = TestUtilities.GetTestFile("preprocess.targets");
            File.WriteAllText(projectFile, "<Project>\r\n  <Import Project=\"preprocess.targets\" />\r\n</Project>");
            File.WriteAllText(importedFile, "<Project>\r\n  <!-- imported text -->\r\n</Project>");

            var build = new Build();
            var evaluation = new ProjectEvaluation { Name = "preprocess.proj", ProjectFile = projectFile, Id = 1 };
            build.EvaluationFolder.AddChild(evaluation);

            // An import without a containing project must not make the background task fail
            evaluation.ImportsFolder.AddChild(new Import(null, importedFile, 1, 1));

            // Enough imports for the background task to still be running when the map is first read
            for (int i = 0; i < 200_000; i++)
            {
                evaluation.ImportsFolder.AddChild(new Import("other.proj", "other.targets", 1, 1));
            }

            evaluation.ImportsFolder.AddChild(new Import(projectFile, importedFile, 2, 3));

            // Read the files up front, so that reading them doesn't give the background task time to finish
            var resolver = new SourceFileResolver((string)null);
            Assert.True(resolver.HasFile(projectFile));
            Assert.True(resolver.HasFile(importedFile));

            var manager = new PreprocessedFileManager(build, resolver);

            Assert.True(manager.CanPreprocess(evaluation));
            Assert.Contains("<!-- imported text -->", manager.GetPreprocessedText(evaluation));
        }
    }
}
