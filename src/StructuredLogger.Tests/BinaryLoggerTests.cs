using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.Build.Logging.StructuredLogger;
using Microsoft.Build.Shared;
using StructuredLogger.Tests;
using Xunit;
using Xunit.Abstractions;
using static StructuredLogger.Tests.TestUtilities;
using ArchiveFileEventArgs = Microsoft.Build.Logging.StructuredLogger.ArchiveFileEventArgs;
using BinaryLogger = Microsoft.Build.Logging.StructuredLogger.BinaryLogger;
using BinaryLogReaderErrorEventArgs = Microsoft.Build.Logging.StructuredLogger.BinaryLogReaderErrorEventArgs;
using BinaryLogRecordKind = Microsoft.Build.Logging.StructuredLogger.BinaryLogRecordKind;
using ReaderErrorType = Microsoft.Build.Logging.StructuredLogger.ReaderErrorType;

namespace Microsoft.Build.UnitTests
{
    public class BinaryLoggerTests
    {
        private readonly ITestOutputHelper output;

        private static string s_testProject = @"
         <Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'>
            <PropertyGroup>
               <TestProperty>Test</TestProperty>
            </PropertyGroup>

            <ItemGroup>
               <TestItem Include=""Test"" />
            </ItemGroup>

            <Target Name='Target1'>
               <Message Text='MessageOutputText'/>
               <Message Text='[$(MSBuildThisFileFullPath)]'/>
            </Target>

            <Target Name='Target2' AfterTargets='Target1'>
               <Exec Command='echo a'/>
            </Target>

            <Target Name='Target3' AfterTargets='Target2'>
               <MSBuild Projects='$(MSBuildThisFileFullPath)' Properties='GP=a' Targets='InnerTarget1'/>
               <MSBuild Projects='$(MSBuildThisFileFullPath)' Properties='GP=b' Targets='InnerTarget1'/>
               <MSBuild Projects='$(MSBuildThisFileFullPath)' Properties='GP=a' Targets='InnerTarget2'/>
               <MSBuild Projects='$(MSBuildThisFileFullPath)' Properties='GP=a' Targets='InnerTarget2'/>
            </Target>

            <Target Name='InnerTarget1'>
               <Message Text='inner target 1'/>
            </Target>

            <Target Name='InnerTarget2'>
               <Message Text='inner target 2'/>
            </Target>
         </Project>";

        public BinaryLoggerTests(ITestOutputHelper output)
        {
            this.output = output;
        }
        private bool BuildProject(string projectFile, string binLog, bool useInMemoryProject)
        {
            File.Delete(binLog);
            var binaryLogger = new BinaryLogger { Parameters = binLog };
            return useInMemoryProject
                ? MSBuild.BuildProjectInMemory(projectFile, binaryLogger)
                : MSBuild.BuildProjectFromFile(projectFile, binaryLogger);
        }

        [Fact]
        public void TestBuildTreeStructureCount()
        {
            var binLog = GetTestFile("1.binlog");
            Assert.True(BuildProject(s_testProject, binLog, false));

            var build = Serialization.Read(binLog);
            BuildAnalyzer.AnalyzeBuild(build);

            var projectEvaluations = build.FindChildrenRecursive<ProjectEvaluation>();
            Assert.Equal(3, projectEvaluations.Count);
            Assert.Equal(3, new HashSet<ProjectEvaluation>(projectEvaluations).Count);

            var projectInvocations = build.FindChildrenRecursive<Project>();
            Assert.Equal(5, projectInvocations.Count);
            Assert.Equal(5, new HashSet<Project>(projectInvocations).Count);

            Assert.Equal(7, build.FindChildrenRecursive<Target>().Count);

            Assert.Equal(10, build.FindChildrenRecursive<Task>().Count);

            var items = build.FindChildrenRecursive<Item>().ToArray();
            // This is flaky because sometimes items will be in the tree and sometimes not
            // so the result could be 4 or 8
            //Assert.Equal(4, items.Length);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false, Skip="https://github.com/KirillOsenkov/MSBuildStructuredLog/issues/295")]
        public void TestBinaryLoggerRoundtrip(bool useInMemoryProject)
        {
            var binLog = GetTestFile("1.binlog");
            Assert.True(BuildProject(s_testProject, binLog, useInMemoryProject));

            var build = Serialization.Read(binLog);
            var xml1 = GetTestFile("1.xml");
            var xml2 = GetTestFile("2.xml");

            build.Children.Where(c => c.TypeName == "Error").Should().BeEmpty("There should be no errors in the build");

            Serialization.Write(build, xml1);

            Serialization.Write(build, GetTestFile("1.buildlog"));
            build = Serialization.Read(GetTestFile("1.buildlog"));

            Serialization.Write(build, xml2);

            AssertEx.EqualOrDiff(File.ReadAllText(xml1), File.ReadAllText(xml2));

            build = XlinqLogReader.ReadFromXml(xml1);
            Serialization.Write(build, GetTestFile("3.xml"));
            AssertEx.EqualOrDiff(File.ReadAllText(xml1), File.ReadAllText(GetTestFile("3.xml")));

            build = Serialization.Read(xml1);
            Serialization.Write(build, GetTestFile("4.xml"));

            AssertEx.EqualOrDiff(File.ReadAllText(xml1), File.ReadAllText(GetTestFile("4.xml")));
        }

        private static string s_evaluationTestProject = @"
         <Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'>
            <PropertyGroup>
               <TestProperty>Test</TestProperty>
               <EscapedProperty>a%3Bb</EscapedProperty>
               <EmptyProperty></EmptyProperty>
            </PropertyGroup>

            <ItemDefinitionGroup>
               <TestItem>
                  <DefaultMetadata>default</DefaultMetadata>
               </TestItem>
            </ItemDefinitionGroup>

            <ItemGroup>
               <TestItem Include='Test' TestMetadata='value' EscapedMetadata='c%3Bd' />
               <TestItem Include='e%3Bf' />
               <OtherItem Include='Other' />
            </ItemGroup>

            <Target Name='Target1' />
         </Project>";

        [Fact]
        public void BuildLogsSameEvaluationDataAsMSBuild()
        {
            var binLog = GetTestFile("evaluation-build.binlog");
            var msbuildBinLog = GetTestFile("evaluation-build-msbuild.binlog");

            Assert.True(MSBuild.BuildProjectFromFile(
                s_evaluationTestProject,
                new BinaryLogger { Parameters = binLog },
                new Microsoft.Build.Logging.BinaryLogger { Parameters = msbuildBinLog }));

            AssertSameEvaluationData(binLog, msbuildBinLog);
        }

        [Fact]
        public void ProjectCollectionLogsSameEvaluationDataAsMSBuild()
        {
            // A build logs ItemDictionary<ProjectItemInstance>, a ProjectCollection logs
            // ItemDictionary<ProjectItem>. Do both in the same process.
            Assert.True(BuildProject(s_testProject, GetTestFile("evaluation-before.binlog"), useInMemoryProject: false));

            var binLog = GetTestFile("evaluation-collection.binlog");
            var msbuildBinLog = GetTestFile("evaluation-collection-msbuild.binlog");

            var loggers = new ILogger[]
            {
                new BinaryLogger { Parameters = binLog },
                new Microsoft.Build.Logging.BinaryLogger { Parameters = msbuildBinLog }
            };

            using (var projectCollection = new Evaluation.ProjectCollection(
                globalProperties: null,
                loggers,
                Evaluation.ToolsetDefinitionLocations.Default))
            {
                MSBuild.CreateInMemoryProject(s_evaluationTestProject, projectCollection);
                projectCollection.UnregisterAllLoggers();
            }

            // MSBuild 17 writes the type name instead of the include for a ProjectItem,
            // so its log can't be used as the reference for items here.
            var expectedItems = new[]
            {
                "OtherItem: Other ",
                "TestItem: Test DefaultMetadata = default, EscapedMetadata = c;d, TestMetadata = value",
                "TestItem: e;f DefaultMetadata = default"
            };

            AssertSameEvaluationData(binLog, msbuildBinLog, expectedItems);
        }

        private static void AssertSameEvaluationData(string binLog, string msbuildBinLog, string[] expectedItems = null)
        {
            var actual = Serialization.Read(binLog).FindChildrenRecursive<ProjectEvaluation>();
            var expected = Serialization.Read(msbuildBinLog).FindChildrenRecursive<ProjectEvaluation>();

            Assert.NotEmpty(expected);
            Assert.Equal(expected.Count, actual.Count);

            for (int i = 0; i < expected.Count; i++)
            {
                var expectedProperties = expected[i].GetProperties();
                Assert.Equal("Test", expectedProperties["TestProperty"]);
                Assert.Equal(expectedProperties, actual[i].GetProperties());

                var items = expectedItems ?? GetItems(expected[i]);
                Assert.NotEmpty(items);
                Assert.Equal(items, GetItems(actual[i]));
            }

            static string[] GetItems(ProjectEvaluation evaluation) => evaluation
                .FindChildrenRecursive<Item>()
                .Select(item => $"{(item.Parent as NamedNode)?.Name}: {item.Text} {string.Join(", ", item.Children.OfType<Metadata>().Select(m => m.ToString()).OrderBy(m => m, StringComparer.Ordinal))}")
                .ToArray();
        }

        [Fact]
        public void TestReaderWriterRoundtripEquality()
        {
            var binLog = GetTestFile("1.binlog");
            Assert.True(BuildProject(s_testProject, binLog, false));
            var replayedBinlog = GetTestFile("1-replayed.binlog");
            File.Delete(replayedBinlog);

            //need to have in this repo
            var logReader = new Logging.StructuredLogger.BinaryLogReplayEventSource();

            BinaryLogger outputBinlog = new BinaryLogger()
            {
                Parameters = $"LogFile={replayedBinlog};OmitInitialInfo"
            };
            outputBinlog.Initialize(logReader);
            logReader.Replay(binLog);
            outputBinlog.Shutdown();

            //assert here
            AssertBinlogsHaveEqualContent(binLog, replayedBinlog);

            // If this assertation complicates development - it can possibly be removed
            // The structured equality above should be enough.
            AssertFilesAreBinaryEqualAfterUnpack(binLog, replayedBinlog);
        }

        [Fact]
        public void Replay_EventFilter_ProducesAValidCompactBinlog()
        {
            var metadataSeen = new List<BinaryLogEventMetadata>();
            var reader = new BinLogReader
            {
                EventFilter = metadata =>
                {
                    metadataSeen.Add(metadata);
                    return metadata.BuildEventContext == null ||
                           metadata.BuildEventContext.ProjectContextId == 101 ||
                           metadata.OriginalBuildEventContext?.ProjectContextId == 101;
                }
            };

            string outputPath = GetTestFile("filtered-replay.binlog");
            File.Delete(outputPath);

            var outputLogger = new BinaryLogger
            {
                Parameters = $"LogFile={outputPath};OmitInitialInfo",
                CollectProjectImports = BinaryLogger.ProjectImportsCollectionMode.None,
            };

            outputLogger.Initialize(reader);
            using (var input = CreateFilteredReplayStream())
            {
                reader.Replay(input);
            }
            outputLogger.Shutdown();

            metadataSeen.Should().Contain(metadata =>
                metadata.RecordKind == BinaryLogRecordKind.Warning &&
                metadata.BuildEventContext != null &&
                metadata.BuildEventContext.ProjectContextId == 202);
            metadataSeen.Should().Contain(metadata =>
                metadata.RecordKind == BinaryLogRecordKind.TargetSkipped &&
                metadata.OriginalBuildEventContext != null &&
                metadata.OriginalBuildEventContext.ProjectContextId == 101);

            var replayedEvents = new List<BuildEventArgs>();
            var outputReader = new BinLogReader();
            outputReader.AnyEventRaised += (_, args) => replayedEvents.Add(args);
            outputReader.Replay(outputPath);

            replayedEvents.Should().Contain(e =>
                e.GetType() == typeof(BuildMessageEventArgs) &&
                e.Message == "selected message");
            replayedEvents.Should().NotContain(e => e is BuildWarningEventArgs);
            replayedEvents.Should().ContainSingle(e => e is TargetSkippedEventArgs);

            var replayedStrings = new List<string>();
            var recordReader = new BinLogReader();
            recordReader.OnStringRead += (text, _) => replayedStrings.Add(text);
            using (var file = File.OpenRead(outputPath))
            using (var gzip = new System.IO.Compression.GZipStream(
                file,
                System.IO.Compression.CompressionMode.Decompress))
            using (var buffered = new BufferedStream(gzip, 32768))
            {
                recordReader.ReadRecordsFromDecompressedStream(buffered, includeAuxiliaryRecords: true)
                    .ToList();
            }

            replayedStrings.Should().NotContain("excluded warning");
            replayedStrings.Should().NotContain("WARN");
        }

        [Fact]
        public void Replay_EventFilter_PreservesTruncationRecoveryWhenRejectingEvents()
        {
            using var stream = CreateBinlogStream(withEndOfFileMarker: false);

            var reader = new BinLogReader
            {
                EventFilter = _ => false,
            };

            Action replay = () => reader.Replay(stream);

            replay.Should().NotThrow();
            reader.HasEncounteredTruncation.Should().BeTrue();
        }

        [Fact]
        public void Read_EventFilter_PreservesTruncationRecoveryInsideRejectedEvent()
        {
            byte[] full = WriteEventRecords(count: 6, withEndOfFileMarker: false);
            byte[] truncated = full.Take(full.Length / 2).ToArray();

            var memoryStream = new MemoryStream(truncated);
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(
                binaryReader,
                BinaryLogger.FileFormatVersion);

            Action read = () =>
            {
                while (reader.Read(_ => false) != null)
                {
                }
            };

            read.Should().NotThrow();
            reader.ReachedEndOfStreamPrematurely.Should().BeTrue();
        }

        /// <summary>
        /// https://github.com/KirillOsenkov/MSBuildStructuredLog/issues/936
        /// </summary>
        [Fact]
        public void Replay_InitializesStringsWhenBinlogHasNoCulture()
        {
            Strings.Initialize("de-DE");
            Strings.Culture.Should().Be("de-DE");

            using var stream = CreateFilteredReplayStream();
            new BinLogReader().Replay(stream);

            Strings.Culture.Should().Be("en-US");
        }

        /// <summary>
        /// https://github.com/KirillOsenkov/MSBuildStructuredLog/issues/491
        /// </summary>
        [Fact]
        public void StatisticsCloseTheBinlog()
        {
            var binLog = GetTestFile("stats.binlog");
            using (var stream = CreateFilteredReplayStream())
            using (var file = File.Create(binLog))
            {
                stream.CopyTo(file);
            }

            BinlogStats.Calculate(binLog).RecordCount.Should().BeGreaterThan(0);

            using (new FileStream(binLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }
        }

        [Fact]
        public void Replay_EventFilter_RetainsRequiredCulturePreamble()
        {
            using var stream = CreateCulturePreambleStream();
            AssertCulturePreambleRetained(stream);
        }

        [Fact]
        public void Replay_EventFilter_RetainsRequiredCulturePreambleForLegacyFormat()
        {
            using var stream = CreateCulturePreambleStream(fileFormatVersion: 14);
            AssertCulturePreambleRetained(stream);
        }

        private static void AssertCulturePreambleRetained(Stream stream)
        {
            var replayedEvents = new List<BuildEventArgs>();
            var reader = new BinLogReader
            {
                EventFilter = _ => false,
            };
            reader.AnyEventRaised += (_, args) => replayedEvents.Add(args);

            reader.Replay(stream);

            var cultureMessages = replayedEvents
                .OfType<BuildMessageEventArgs>()
                .Where(message =>
                    message.SenderName == "BinaryLogger" &&
                    message.Message.StartsWith("CurrentUICulture", StringComparison.Ordinal))
                .ToList();
            cultureMessages.Should().ContainSingle();
        }

        [Fact]
        public void Replay_EventFilter_PropagatesFilterExceptionsWithoutLeakingWorkers()
        {
            var expected = new InvalidOperationException("filter failed");
            ThreadPool.GetAvailableThreads(out int availableWorkersBefore, out _);

            for (int i = 0; i < 8; i++)
            {
                using var stream = CreateFilteredReplayStream();
                var reader = new BinLogReader
                {
                    EventFilter = _ => throw expected,
                };

                Action replay = () => reader.Replay(stream);

                replay.Should().Throw<BinaryLogEventFilterException>()
                    .Which.InnerException.Should().BeSameAs(expected);
            }

            bool workersReleased = SpinWait.SpinUntil(
                () =>
                {
                    ThreadPool.GetAvailableThreads(out int availableWorkersAfter, out _);
                    return availableWorkersAfter >= availableWorkersBefore;
                },
                TimeSpan.FromSeconds(5));

            workersReleased.Should().BeTrue("filter failures must not leave replay workers blocked");
        }

        private static void AssertFilesAreBinaryEqualAfterUnpack(string firstPath, string secondPath)
        {
            using var br1 = Logging.StructuredLogger.BinaryLogReplayEventSource.OpenReader(firstPath);
            using var br2 = Logging.StructuredLogger.BinaryLogReplayEventSource.OpenReader(secondPath);
            const int bufferSize = 4096;

            int readCount = 0;
            while (br1.ReadBytes(bufferSize) is { Length: > 0 } bytes1)
            {
                var bytes2 = br2.ReadBytes(bufferSize);

                bytes1.Should().BeEquivalentTo(bytes2,
                    $"Buffers starting at position {readCount} differ. First:{Environment.NewLine}{string.Join(",", bytes1)}{Environment.NewLine}Second:{Environment.NewLine}{string.Join(",", bytes2)}");
                readCount += bufferSize;
            }

            br2.ReadBytes(bufferSize).Length.Should().Be(0, "Second buffer contains bytes after first file end");
        }

        private static void AssertBinlogsHaveEqualContent(string firstPath, string secondPath)
        {
            using var reader1 = Logging.StructuredLogger.BinaryLogReplayEventSource.OpenBuildEventsReader(firstPath);
            using var reader2 = Logging.StructuredLogger.BinaryLogReplayEventSource.OpenBuildEventsReader(secondPath);

            Dictionary<string, string> embedFiles1 = new();
            Dictionary<string, string> embedFiles2 = new();

            reader1.ArchiveFileEncountered += arg
                => AddArchiveFile(embedFiles1, arg);
            reader2.ArchiveFileEncountered += arg
               => AddArchiveFile(embedFiles2, arg);

            // Pull events from both logs simultaneously and compare them
            int i = 0;
            while (reader1.Read() is { } logRecord1)
            {
                i++;
                var logRecord2 = reader2.Read();

                logRecord1.Should().BeEquivalentTo(logRecord2,
                    $"Binlogs ({firstPath} and {secondPath}) should be equal at event {i}");
            }
            // Read the second reader - to confirm there are no more events
            //  and to force the embedded files to be read.
            reader2.Read().Should().BeNull($"Binlogs ({firstPath} and {secondPath}) are not equal - second has more events >{i + 1}");

            Assert.Equal(embedFiles1, embedFiles2);
            embedFiles1.Should().NotBeEmpty();

            void AddArchiveFile(Dictionary<string, string> files, ArchiveFileEventArgs arg)
            {
                files.Add(arg.ArchiveFile.FullPath, arg.ArchiveFile.Text);
            }
        }

        [Fact]
        public void ForwardCompatibleRead_HandleAppendOnlyChanges()
        {
            // Let's not write any strings prior the first event - to make locating (and overwriting) the size byte(s) easier.
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            // Some future data that are not known in current version
            binaryWriter.Write(new byte[] { 1, 2, 3, 4 });


            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            Serialization.Read7BitEncodedInt(binaryReader);
            int eventSizePos = (int)memoryStream.Position;
            int eventSize = Serialization.Read7BitEncodedInt(binaryReader);
            int positionAfterFirstEventSize = (int)memoryStream.Position;
            memoryStream.Position = eventSizePos;
            // the extra 4 bytes
            Serialization.Write7BitEncodedInt(binaryWriter, eventSize + 4);
            memoryStream.Position.Should().Be(positionAfterFirstEventSize, "The event size need to be overwritten in place - without overwriting any bytes after the size info");
            memoryStream.Position = positionAfterFirstEvent;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEventParts = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedError = (BuildErrorEventArgs)buildEventArgsReader.Read();

            readerErrors.Count.Should().Be(1);
            readerErrors[0].ErrorType.Should().Be(ReaderErrorType.UnknownEventData);
            readerErrors[0].RecordKind.Should().Be(BinaryLogRecordKind.Error);

            deserializedError.Should().BeEquivalentTo(error);

            var deserializedFinished = (BuildFinishedEventArgs)buildEventArgsReader.Read();

            readerErrors.Count.Should().Be(1);

            deserializedFinished.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleUnknownEvent()
        {
            // Let's not write any strings prior the first event - to make locating (and overwriting) the event type byte(s) easier.
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            Serialization.Read7BitEncodedInt(binaryReader);
            int eventSizePos = (int)memoryStream.Position;
            memoryStream.Position = 0;

            // some future type that is not known in current version
            BinaryLogRecordKind unknownType = (BinaryLogRecordKind)Enum.GetValues(typeof(BinaryLogRecordKind)).Cast<BinaryLogRecordKind>().Select(e => (int)e).Max() + 2;
            Serialization.Write7BitEncodedInt(binaryWriter, (int)unknownType);
            memoryStream.Position.Should().Be(eventSizePos, "The event type need to be overwritten in place - without overwriting any bytes after the type info");
            memoryStream.Position = positionAfterFirstEvent;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            using var buildEventArgsReader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.Should().Be(1);
            readerErrors[0].ErrorType.Should().Be(ReaderErrorType.UnknownEventType);
            readerErrors[0].RecordKind.Should().Be(unknownType);

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleMismatchedFormatOfEvent()
        {
            // BuildErrorEventArgs error = new("Subcategory", "Code", "File", 1, 2, 3, 4, "Message", "HelpKeyword", "SenderName");
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            Serialization.Read7BitEncodedInt(binaryReader);
            int eventSize = Serialization.Read7BitEncodedInt(binaryReader);
            // overwrite the entire event with garbage
            binaryWriter.Write(Enumerable.Repeat(byte.MaxValue, eventSize).ToArray());

            memoryStream.Position.Should().Be(positionAfterFirstEvent, "The event need to be overwritten in place - without overwriting any bytes after the size info");

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.Should().Be(1);
            readerErrors[0].ErrorType.Should().Be(ReaderErrorType.UnknownFormatOfEventData);
            readerErrors[0].RecordKind.Should().Be(BinaryLogRecordKind.Error);
            readerErrors[0].GetFormattedMessage().Should().Contain("FormatException");

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleRemovalOfDataFromEventDefinition()
        {
            // BuildErrorEventArgs error = new("Subcategory", "Code", "File", 1, 2, 3, 4, "Message", "HelpKeyword", "SenderName");
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            Serialization.Read7BitEncodedInt(binaryReader);
            int eventSizePos = (int)memoryStream.Position;
            int eventSize = Serialization.Read7BitEncodedInt(binaryReader);
            int positionAfterFirstEventSize = (int)memoryStream.Position;
            memoryStream.Position = eventSizePos;
            // simulate there are 4 bytes less in the future version of the event - while our reader expects those
            Serialization.Write7BitEncodedInt(binaryWriter, eventSize - 4);
            memoryStream.Position.Should().Be(positionAfterFirstEventSize, "The event size need to be overwritten in place - without overwriting any bytes after the size info");
            // remove the 4 bytes - so that actual size of event is inline with it's written size.
            memoryStream.Position = positionAfterFirstEvent - 4;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.Should().Be(1);
            readerErrors[0].ErrorType.Should().Be(ReaderErrorType.UnknownFormatOfEventData);
            readerErrors[0].RecordKind.Should().Be(BinaryLogRecordKind.Error);
            readerErrors[0].GetFormattedMessage().Should().Contain("EndOfStreamException");

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        // ---------------------------------------------------------------------------------------
        // Binlog format v28: structured RAR diagnostic events (dotnet/msbuild#14599, #14601).
        //
        // The three *_Deserializes tests below feed hand-written bytes to the reader, using
        // fileFormatVersion 9 to keep the framing plain (pre-length-prefixing, pre-string-
        // deduplication). They pin the field order independently of our own writer. The
        // *_RoundTrips tests after them go through BuildEventArgsWriter at the current format
        // version, so string deduplication and record length prefixes are covered too.
        // ---------------------------------------------------------------------------------------

        [Fact]
        public void AssemblyResolutionSearchTrace_Deserializes()
        {
            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);

            Serialization.Write7BitEncodedInt(binaryWriter, (int)BinaryLogRecordKind.AssemblyResolutionSearchTrace);

            // ReadBuildEventArgsFields(readImportance: true): no flags set, but fileFormatVersion(9) < 13
            // means Importance is read unconditionally regardless of flags.
            Serialization.Write7BitEncodedInt(binaryWriter, 0 /* BuildEventArgsFieldFlags.None */);
            Serialization.Write7BitEncodedInt(binaryWriter, (int)MessageImportance.Normal);

            binaryWriter.WriteOptionalString("MyAssembly, Version=1.0.0.0");
            binaryWriter.WriteOptionalString("MSIL");

            Serialization.Write7BitEncodedInt(binaryWriter, 2); // SearchAttempts.Count

            // Attempt 1: considered and rejected (file not found).
            binaryWriter.Write((byte)0); // AssemblyResolutionSearchAttemptContext.None
            binaryWriter.WriteOptionalString(@"C:\libs\MyAssembly.dll");
            binaryWriter.WriteOptionalString(@"C:\libs");
            binaryWriter.WriteOptionalString(null); // ParentAssembly
            binaryWriter.WriteOptionalString(null); // AssemblyName
            Serialization.Write7BitEncodedInt(binaryWriter, (int)AssemblyResolutionSearchResult.FileNotFound);
            binaryWriter.WriteOptionalString("MSIL");
            binaryWriter.Write(false); // IsAssemblyFoldersExSearch

            // Attempt 2: fusion name mismatch, same search path/parent/AssemblyFoldersEx as attempt 1 -
            // exercises the reader's "unchanged, inherit from previous attempt" fallback.
            binaryWriter.Write((byte)(AssemblyResolutionSearchAttemptContext.SearchPathUnchanged
                | AssemblyResolutionSearchAttemptContext.ParentAssemblyUnchanged
                | AssemblyResolutionSearchAttemptContext.AssemblyFoldersExUnchanged));
            binaryWriter.WriteOptionalString(@"C:\other\MyAssembly.dll");
            binaryWriter.WriteOptionalString("MyAssembly, Version=2.0.0.0");
            Serialization.Write7BitEncodedInt(binaryWriter, (int)AssemblyResolutionSearchResult.FusionNamesDidNotMatch);
            binaryWriter.WriteOptionalString("MSIL");

            memoryStream.Position = 0;
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, fileFormatVersion: 9);

            var result = reader.Read();

            reader.LastRecordKind.Should().Be(BinaryLogRecordKind.AssemblyResolutionSearchTrace);
            var searchTrace = result.Should().BeOfType<AssemblyResolutionSearchTraceEventArgs>().Subject;
            searchTrace.RequestedAssemblyName.Should().Be("MyAssembly, Version=1.0.0.0");
            searchTrace.TargetProcessorArchitecture.Should().Be("MSIL");
            searchTrace.SearchAttempts.Should().SatisfyRespectively(
                attempt1 =>
                {
                    attempt1.FileNameAttempted.Should().Be(@"C:\libs\MyAssembly.dll");
                    attempt1.Result.Should().Be(AssemblyResolutionSearchResult.FileNotFound);
                },
                attempt2 =>
                {
                    attempt2.AssemblyName.Should().Be("MyAssembly, Version=2.0.0.0");
                    attempt2.Result.Should().Be(AssemblyResolutionSearchResult.FusionNamesDidNotMatch);
                    attempt2.SearchPath.Should().Be(@"C:\libs", "unchanged from attempt 1, not re-written on the wire");
                    attempt2.ParentAssembly.Should().BeNull("unchanged from attempt 1, not re-written on the wire");
                    attempt2.IsAssemblyFoldersExSearch.Should().BeFalse("unchanged from attempt 1, not re-written on the wire");
                });
        }

        private static void WriteConflictReferenceDetails(BinaryWriter writer, string fusionName, string fullPath, bool isPrimary, bool isResolved, params (string DependeeFullPath, string[] SourceItemSpecs)[] dependees)
        {
            writer.WriteOptionalString(fusionName);
            writer.WriteOptionalString(fullPath);
            writer.Write(isPrimary);
            writer.Write(isResolved);
            writer.WriteOptionalString(null); // UnresolvedPrimaryItemSpec

            Serialization.Write7BitEncodedInt(writer, 0); // PrimarySourceItemSpecs.Count

            Serialization.Write7BitEncodedInt(writer, dependees.Length);
            foreach (var (dependeeFullPath, sourceItemSpecs) in dependees)
            {
                writer.WriteOptionalString(dependeeFullPath);
                Serialization.Write7BitEncodedInt(writer, sourceItemSpecs.Length);
                foreach (var itemSpec in sourceItemSpecs)
                {
                    writer.WriteOptionalString(itemSpec);
                }
            }
        }

        [Fact]
        public void AssemblyConflictDependencyDetails_Deserializes()
        {
            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);

            Serialization.Write7BitEncodedInt(binaryWriter, (int)BinaryLogRecordKind.AssemblyConflictDependencyDetails);

            Serialization.Write7BitEncodedInt(binaryWriter, 0 /* BuildEventArgsFieldFlags.None */);
            Serialization.Write7BitEncodedInt(binaryWriter, (int)MessageImportance.Low);

            WriteConflictReferenceDetails(binaryWriter, "MyAssembly, Version=2.0.0.0", @"C:\refs\v2\MyAssembly.dll", isPrimary: true, isResolved: true,
                (@"C:\proj\A.csproj", new[] { "MyAssembly" }));
            WriteConflictReferenceDetails(binaryWriter, "MyAssembly, Version=1.0.0.0", @"C:\refs\v1\MyAssembly.dll", isPrimary: false, isResolved: true,
                (@"C:\proj\B.csproj", new[] { "SomeLib" }));

            memoryStream.Position = 0;
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, fileFormatVersion: 9);

            var result = reader.Read();

            reader.LastRecordKind.Should().Be(BinaryLogRecordKind.AssemblyConflictDependencyDetails);
            var details = result.Should().BeOfType<AssemblyConflictDependencyDetailsMessageEventArgs>().Subject;
            details.Victor.FusionName.Should().Be("MyAssembly, Version=2.0.0.0");
            details.Victor.IsPrimary.Should().BeTrue();
            details.Victor.Dependees.Should().ContainSingle().Which.DependeeFullPath.Should().Be(@"C:\proj\A.csproj");
            details.Victim.FusionName.Should().Be("MyAssembly, Version=1.0.0.0");
            details.Victim.Dependees.Should().ContainSingle().Which.SourceItemSpecs.Should().ContainSingle("SomeLib");
        }

        [Fact]
        public void AssemblyConflictWarning_Deserializes()
        {
            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);

            Serialization.Write7BitEncodedInt(binaryWriter, (int)BinaryLogRecordKind.AssemblyConflictWarning);

            // ReadBuildEventArgsFields() always reads the flags header first, readImportance only
            // affects whether Importance is read afterwards (it isn't here, since it's false).
            // ReadDiagnosticFields(fields) below is unconditional regardless of flags or version.
            Serialization.Write7BitEncodedInt(binaryWriter, 0 /* BuildEventArgsFieldFlags.None */);
            binaryWriter.WriteOptionalString(null); // Subcategory
            binaryWriter.WriteOptionalString("MSB3277");
            binaryWriter.WriteOptionalString(null); // File
            binaryWriter.WriteOptionalString(@"C:\proj\A.csproj");
            Serialization.Write7BitEncodedInt(binaryWriter, 0); // LineNumber
            Serialization.Write7BitEncodedInt(binaryWriter, 0); // ColumnNumber
            Serialization.Write7BitEncodedInt(binaryWriter, 0); // EndLineNumber
            Serialization.Write7BitEncodedInt(binaryWriter, 0); // EndColumnNumber

            binaryWriter.WriteOptionalString("MyAssembly");
            Serialization.Write7BitEncodedInt(binaryWriter, (int)AssemblyConflictLossReason.HadLowerVersion);
            WriteConflictReferenceDetails(binaryWriter, "MyAssembly, Version=2.0.0.0", @"C:\refs\v2\MyAssembly.dll", isPrimary: true, isResolved: true,
                (@"C:\proj\A.csproj", new[] { "MyAssembly" }));
            WriteConflictReferenceDetails(binaryWriter, "MyAssembly, Version=1.0.0.0", @"C:\refs\v1\MyAssembly.dll", isPrimary: false, isResolved: true,
                (@"C:\proj\B.csproj", new[] { "SomeLib" }));

            memoryStream.Position = 0;
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, fileFormatVersion: 9);

            var result = reader.Read();

            reader.LastRecordKind.Should().Be(BinaryLogRecordKind.AssemblyConflictWarning);
            var warning = result.Should().BeOfType<AssemblyConflictWarningEventArgs>().Subject;
            warning.Code.Should().Be("MSB3277");
            warning.ProjectFile.Should().Be(@"C:\proj\A.csproj");
            warning.SimpleAssemblyName.Should().Be("MyAssembly");
            warning.LossReason.Should().Be(AssemblyConflictLossReason.HadLowerVersion);
            warning.Victor.FusionName.Should().Be("MyAssembly, Version=2.0.0.0");
            warning.Victim.FusionName.Should().Be("MyAssembly, Version=1.0.0.0");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(8)]
        [InlineData(65)]
        [InlineData(255)]
        public void BuildSubmissionStarted_RoundTripsFlags(int flags)
        {
            var original = new global::StructuredLogger.BinaryLogger.BuildSubmissionStartedEventArgs
            {
                GlobalProperties = new Dictionary<string, string> { ["Configuration"] = "Debug" },
                EntryProjectsFullPath = new[] { @"C:\proj\A.csproj" },
                TargetNames = new[] { "Build" },
                Flags = (global::StructuredLogger.BinaryLogger.BuildRequestDataFlags)flags,
                SubmissionId = 42
            };

            var result = RoundTrip<global::StructuredLogger.BinaryLogger.BuildSubmissionStartedEventArgs>(original);

            Assert.Equal(original.Flags, result.Flags);
            Assert.Equal(original.SubmissionId, result.SubmissionId);
            Assert.Equal(original.GlobalProperties, result.GlobalProperties);
            Assert.Equal(original.EntryProjectsFullPath, result.EntryProjectsFullPath);
            Assert.Equal(original.TargetNames, result.TargetNames);
        }

        // Takes object on purpose: Microsoft.Build.Framework is resolved through MSBuildLocator at run
        // time and is not in the test output folder, and xUnit's discovery reflects over every method
        // signature in this class, so a Framework type in a signature makes it skip the whole assembly.
        private static T RoundTrip<T>(object args) where T : class
        {
            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var writer = new BuildEventArgsWriter(binaryWriter);
            writer.Write((BuildEventArgs)args);

            long length = memoryStream.Length;
            memoryStream.Position = 0;
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);

            var result = reader.Read().Should().BeOfType<T>().Subject;
            memoryStream.Position.Should().Be(length, "the reader must consume the whole record");
            return result;
        }

        private static AssemblyConflictReferenceDetails CreateConflictReferenceDetails(string version, bool isPrimary, bool isResolved) =>
            new(
                $"MyAssembly, Version={version}, Culture=neutral, PublicKeyToken=0123456789abcdef",
                isResolved ? $@"C:\refs\v{version}\MyAssembly.dll" : null,
                isPrimary,
                isResolved,
                isResolved ? null : "MyAssembly",
                isPrimary && isResolved ? new[] { "MyAssembly", "MyAssembly.Alias" } : Array.Empty<string>(),
                new[]
                {
                    new AssemblyConflictDependee(@"C:\proj\A.dll", new[] { "A" }),
                    new AssemblyConflictDependee(@"C:\proj\B.dll", new[] { "B", "B.Other" }),
                });

        [Fact]
        public void AssemblyResolutionSearchTrace_RoundTrips()
        {
            var attempts = new[]
            {
                new AssemblyResolutionSearchAttempt(@"C:\libs\MyAssembly.dll", @"C:\libs", null, null, AssemblyResolutionSearchResult.FileNotFound, null, false),
                new AssemblyResolutionSearchAttempt(@"C:\libs\MyAssembly.exe", @"C:\libs", null, null, AssemblyResolutionSearchResult.NotAFileNameOnDisk, null, false),
                new AssemblyResolutionSearchAttempt(@"C:\other\MyAssembly.dll", @"C:\other", "Parent, Version=1.0.0.0", "MyAssembly, Version=2.0.0.0", AssemblyResolutionSearchResult.FusionNamesDidNotMatch, null, false),
                new AssemblyResolutionSearchAttempt(@"C:\arch\MyAssembly.dll", @"C:\arch", "Parent, Version=1.0.0.0", null, AssemblyResolutionSearchResult.ProcessorArchitectureDoesNotMatch, "X86", false),
                new AssemblyResolutionSearchAttempt(@"C:\afx\MyAssembly.dll", "{AssemblyFoldersEx}", null, null, AssemblyResolutionSearchResult.FileNotFound, null, true),
            };

            var original = new AssemblyResolutionSearchTraceEventArgs(
                "MyAssembly, Version=1.0.0.0",
                "MSIL",
                attempts,
                "ResolveAssemblyReference",
                MessageImportance.Normal,
                new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc))
            {
                BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7),
                ProjectFile = @"C:\proj\A.csproj",
            };

            var result = RoundTrip<AssemblyResolutionSearchTraceEventArgs>(original);

            result.RequestedAssemblyName.Should().Be(original.RequestedAssemblyName);
            result.TargetProcessorArchitecture.Should().Be(original.TargetProcessorArchitecture);
            result.SearchAttempts.Should().BeEquivalentTo(original.SearchAttempts, options => options.WithStrictOrdering());
            result.Importance.Should().Be(original.Importance);
            result.Timestamp.Should().Be(original.Timestamp);
            result.BuildEventContext.Should().Be(original.BuildEventContext);
            result.ProjectFile.Should().Be(original.ProjectFile);
            result.SenderName.Should().Be(original.SenderName);
        }

        [Fact]
        public void AssemblyConflictDependencyDetails_RoundTrips()
        {
            var original = new AssemblyConflictDependencyDetailsMessageEventArgs(
                CreateConflictReferenceDetails("2.0.0.0", isPrimary: true, isResolved: true),
                CreateConflictReferenceDetails("1.0.0.0", isPrimary: false, isResolved: true),
                "ResolveAssemblyReference",
                MessageImportance.Low,
                new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc))
            {
                BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7),
                ProjectFile = @"C:\proj\A.csproj",
            };

            var result = RoundTrip<AssemblyConflictDependencyDetailsMessageEventArgs>(original);

            result.Victor.Should().BeEquivalentTo(original.Victor, options => options.WithStrictOrdering());
            result.Victim.Should().BeEquivalentTo(original.Victim, options => options.WithStrictOrdering());
            result.Importance.Should().Be(original.Importance);
            result.Timestamp.Should().Be(original.Timestamp);
            result.BuildEventContext.Should().Be(original.BuildEventContext);
            result.ProjectFile.Should().Be(original.ProjectFile);
        }

        [Fact]
        public void AssemblyConflictWarning_RoundTrips()
        {
            var original = new AssemblyConflictWarningEventArgs(
                "MyAssembly",
                AssemblyConflictLossReason.HadLowerVersion,
                CreateConflictReferenceDetails("2.0.0.0", isPrimary: false, isResolved: true),
                CreateConflictReferenceDetails("1.0.0.0", isPrimary: true, isResolved: false),
                "MSB3277",
                @"C:\proj\A.csproj",
                12,
                34,
                "MSBuild.ResolveAssemblyReference.FoundConflicts",
                "ResolveAssemblyReference",
                new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc))
            {
                BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7),
                ProjectFile = @"C:\proj\A.csproj",
            };

            var result = RoundTrip<AssemblyConflictWarningEventArgs>(original);

            result.SimpleAssemblyName.Should().Be(original.SimpleAssemblyName);
            result.LossReason.Should().Be(original.LossReason);
            result.Victor.Should().BeEquivalentTo(original.Victor, options => options.WithStrictOrdering());
            result.Victim.Should().BeEquivalentTo(original.Victim, options => options.WithStrictOrdering());
            result.Code.Should().Be(original.Code);
            result.File.Should().Be(original.File);
            result.LineNumber.Should().Be(original.LineNumber);
            result.ColumnNumber.Should().Be(original.ColumnNumber);
            result.HelpKeyword.Should().Be(original.HelpKeyword);
            result.Timestamp.Should().Be(original.Timestamp);
            result.BuildEventContext.Should().Be(original.BuildEventContext);
            result.ProjectFile.Should().Be(original.ProjectFile);
            result.Message.Should().Be(original.Message);
        }

        [Fact]
        public void MSBuildServerLifecycle_RoundTrips()
        {
            var original = new MSBuildServerLifecycleEventArgs(
                MSBuildServerLifecycleKind.NotUsed,
                4242,
                "The server was not used because the build was not started by dotnet CLI.",
                "NotDotnetCli",
                "MSBuild server not used.",
                MessageImportance.Low,
                shortLived: true)
            {
                BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7),
            };

            var result = RoundTrip<MSBuildServerLifecycleEventArgs>(original);

            result.Kind.Should().Be(original.Kind);
            result.ProcessId.Should().Be(original.ProcessId);
            result.Reason.Should().Be(original.Reason);
            result.ReasonCode.Should().Be(original.ReasonCode);
            result.ShortLived.Should().Be(original.ShortLived);
            result.Message.Should().Be(original.Message);
            result.Importance.Should().Be(original.Importance);
            result.BuildEventContext.Should().Be(original.BuildEventContext);
        }

        [Fact]
        public void LoggersRegistered_RoundTrips()
        {
            var loggers = new[]
            {
                new RegisteredLoggerInfo("BinaryLogger", new[] { @"C:\logs\build.binlog" }, LoggerVerbosity.Diagnostic, @"LogFile=C:\logs\build.binlog"),
                new RegisteredLoggerInfo("ConsoleLogger", Array.Empty<string>(), null, null),
                new RegisteredLoggerInfo("FileLogger", new[] { @"C:\logs\a.log", @"C:\logs\b.log" }, LoggerVerbosity.Minimal, null),
            };

            var original = new LoggersRegisteredEventArgs(
                loggers,
                @"BinaryLogger wrote to: C:\logs\build.binlog; FileLogger wrote to: C:\logs\a.log, C:\logs\b.log",
                helpKeyword: null,
                senderName: null,
                new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc))
            {
                BuildEventContext = BuildEventContext.Invalid,
            };

            var result = RoundTrip<LoggersRegisteredEventArgs>(original);

            result.Loggers.Should().BeEquivalentTo(original.Loggers, options => options.WithStrictOrdering());
            result.Message.Should().Be(original.Message);
            result.Timestamp.Should().Be(original.Timestamp);
            result.BuildEventContext.Should().Be(original.BuildEventContext);
        }

        // ---------------------------------------------------------------------------------------
        // Truncated / interrupted binlog recovery.
        //
        // A build that is hard-killed (test-run timeout killer, taskkill /F, CI job cancel, OOM,
        // crash) never runs BinaryLogger.Shutdown(), so its .binlog is missing the trailing
        // EndOfFile marker (and the gzip footer). The reader must recover every complete record
        // written before the cut, stop cleanly instead of throwing, and flag the log as truncated
        // so the viewer/CLI can tell the user the log was "recovered" and is "partial".
        // ---------------------------------------------------------------------------------------

        [Fact]
        public void InterruptedLog_ReadStopsCleanlyAndFlagsTruncation()
        {
            // No EndOfFile marker => the producing build was interrupted before it finalized the log.
            byte[] records = WriteEventRecords(count: 5, withEndOfFileMarker: false);

            var (recovered, truncated, thrown) = ReadAllEvents(records);

            thrown.Should().BeNull("a truncated log must stop cleanly, not throw");
            recovered.Should().Be(5, "every complete record written before the cut is still recoverable");
            truncated.Should().BeTrue("a stream that ends without an EndOfFile marker is a truncated log");
        }

        [Fact]
        public void FinalizedLog_ReadDoesNotFlagTruncation()
        {
            // A cleanly shut-down build terminates the record stream with an EndOfFile marker.
            byte[] records = WriteEventRecords(count: 5, withEndOfFileMarker: true);

            var (recovered, truncated, thrown) = ReadAllEvents(records);

            thrown.Should().BeNull();
            recovered.Should().Be(5);
            truncated.Should().BeFalse("an EndOfFile marker means the log was finalized - not truncated");
        }

        [Theory]
        [InlineData(0.90)]
        [InlineData(0.60)]
        [InlineData(0.35)]
        [InlineData(0.15)]
        public void TruncatedLog_ReadRecoversPrefixWithoutThrowing(double keptFraction)
        {
            // Cut the stream at an arbitrary offset to hit both record-boundary and mid-record
            // truncation. Whatever the cut, reading must never throw and must flag truncation.
            byte[] full = WriteEventRecords(count: 8, withEndOfFileMarker: true);
            int keep = Math.Max(1, (int)(full.Length * keptFraction));
            byte[] truncatedRecords = full.Take(keep).ToArray();

            var (recovered, truncated, thrown) = ReadAllEvents(truncatedRecords);

            thrown.Should().BeNull("mid-stream truncation must be handled without crashing");
            truncated.Should().BeTrue("a cut stream loses its EndOfFile marker");
            recovered.Should().BeInRange(0, 8);
        }

        [Fact]
        public void ReadRaw_TruncatedLog_ReturnsSyntheticEndOfFileWithoutThrowing()
        {
            // The raw record path backs BinlogTool `dumprecords` / ChunkBinlog, which used to crash
            // (0xE0434352) on a truncated log. It must now terminate at a synthetic EndOfFile.
            byte[] full = WriteEventRecords(count: 6, withEndOfFileMarker: false);
            byte[] truncatedRecords = full.Take(full.Length / 2).ToArray();

            var memoryStream = new MemoryStream(truncatedRecords);
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);

            Exception thrown = null;
            bool reachedEndOfFile = false;
            try
            {
                for (int guard = 0; guard < 10_000; guard++)
                {
                    var raw = reader.ReadRaw();
                    if (raw.RecordKind == BinaryLogRecordKind.EndOfFile)
                    {
                        reachedEndOfFile = true;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            thrown.Should().BeNull("the raw reader must stop cleanly on a truncated log instead of crashing");
            reachedEndOfFile.Should().BeTrue("raw reading terminates at a synthetic EndOfFile");
            reader.ReachedEndOfStreamPrematurely.Should().BeTrue();
        }

        [Fact]
        public void Replay_InterruptedLog_SetsHasEncounteredTruncation()
        {
            // End-to-end through the real seam: gzip + file header + BinLogReader.Replay.
            using var stream = CreateBinlogStream(withEndOfFileMarker: false);

            var reader = new BinLogReader();
            reader.Replay(stream);

            reader.HasEncounteredTruncation.Should().BeTrue();
        }

        [Fact]
        public void Replay_FinalizedLog_DoesNotSetTruncation()
        {
            using var stream = CreateBinlogStream(withEndOfFileMarker: true);

            var reader = new BinLogReader();
            reader.Replay(stream);

            reader.HasEncounteredTruncation.Should().BeFalse();
        }

        [Fact]
        public void ReadBuild_InterruptedLog_SurfacesRecoveredPartialError()
        {
            // The user-facing behavior: a truncated binlog opens as a build carrying exactly one
            // clear "recovered a partial binlog" error (message text mirrors BinaryLog.cs).
            using var stream = CreateBinlogStream(withEndOfFileMarker: false);

            var build = BinaryLog.ReadBuild(stream);

            build.Should().NotBeNull();
            var truncationErrors = build.FindChildrenRecursive<Microsoft.Build.Logging.StructuredLogger.Error>(
                e => e.Text != null && e.Text.StartsWith("Recovered a partial binlog"));
            truncationErrors.Should().ContainSingle("a truncated binlog is surfaced as a single 'recovered a partial binlog' error");
        }

        [Fact]
        public void ReadBuild_FinalizedLog_HasNoTruncationError()
        {
            using var stream = CreateBinlogStream(withEndOfFileMarker: true);

            var build = BinaryLog.ReadBuild(stream);

            build.Should().NotBeNull();
            var truncationErrors = build.FindChildrenRecursive<Microsoft.Build.Logging.StructuredLogger.Error>(
                e => e.Text != null && e.Text.StartsWith("Recovered a partial binlog"));
            truncationErrors.Should().BeEmpty("a finalized binlog must not report truncation");
        }

        // Writes `count` well-formed build event records as a raw record stream (no file header, no
        // gzip), mirroring the ForwardCompatibleRead_* tests. Optionally terminates with an EndOfFile
        // marker to represent a cleanly finalized log.
        private static byte[] WriteEventRecords(int count, bool withEndOfFileMarker)
        {
            var memoryStream = new MemoryStream();
            var binaryWriter = new BinaryWriter(memoryStream);
            var writer = new BuildEventArgsWriter(binaryWriter);

            for (int i = 0; i < count; i++)
            {
                writer.Write(CreateEvent(i));
            }

            binaryWriter.Flush();

            if (withEndOfFileMarker)
            {
                // The EndOfFile terminator is written straight to the underlying stream (as
                // BinaryLogger.Shutdown does with stream.WriteByte), not through the record-framing
                // writer, which buffers into a discarded per-record stream.
                memoryStream.WriteByte((byte)BinaryLogRecordKind.EndOfFile);
            }

            return memoryStream.ToArray();
        }

        // Builds a complete gzip-compressed binlog stream (file header + records) the way
        // BinaryLogger writes one, optionally without the trailing EndOfFile marker to simulate a
        // hard-killed build. The gzip itself is valid; only the record stream inside is unterminated.
        private static Stream CreateBinlogStream(bool withEndOfFileMarker)
        {
            var decompressed = new MemoryStream();
            var binaryWriter = new BinaryWriter(decompressed);

            // File header: fileFormatVersion + minimumReaderVersion, both raw Int32 (v18+).
            binaryWriter.Write(BinaryLogger.FileFormatVersion);
            binaryWriter.Write(BinaryLogger.FileFormatVersion);

            var writer = new BuildEventArgsWriter(binaryWriter);
            writer.Write(new BuildStartedEventArgs("Build started", helpKeyword: null));
            for (int i = 0; i < 4; i++)
            {
                writer.Write(CreateEvent(i));
            }

            binaryWriter.Flush();

            if (withEndOfFileMarker)
            {
                // Terminator written directly to the stream, matching BinaryLogger.Shutdown.
                decompressed.WriteByte((byte)BinaryLogRecordKind.EndOfFile);
            }

            decompressed.Position = 0;

            var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                decompressed.CopyTo(gzip);
            }

            compressed.Position = 0;
            return compressed;
        }

        private static Stream CreateFilteredReplayStream()
        {
            var selectedContext = new BuildEventContext(1, 1, 1, 1, 101, 11, 111);
            var excludedContext = new BuildEventContext(1, 1, 2, 2, 202, 22, 222);
            var skippedContext = new BuildEventContext(1, 1, 3, 3, 303, 33, 333);

            var selectedMessage = new BuildMessageEventArgs(
                "selected message", "Help", "Sender", MessageImportance.Normal)
            {
                BuildEventContext = selectedContext,
            };

            var excludedWarning = new BuildWarningEventArgs(
                "Subcategory", "WARN", "File.cs", 1, 2, 3, 4,
                "excluded warning", "Help", "Sender")
            {
                BuildEventContext = excludedContext,
            };

            var targetSkipped = new TargetSkippedEventArgs("target skipped")
            {
                BuildEventContext = skippedContext,
                OriginalBuildEventContext = selectedContext,
                TargetName = "SkippedTarget",
                TargetFile = "Targets.targets",
                ProjectFile = "Project.csproj",
                BuildReason = TargetBuiltReason.DependsOn,
                SkipReason = TargetSkipReason.PreviouslyBuiltSuccessfully,
                OriginallySucceeded = true,
            };

            var decompressed = new MemoryStream();
            var binaryWriter = new BinaryWriter(decompressed);
            binaryWriter.Write(BinaryLogger.FileFormatVersion);
            binaryWriter.Write(BinaryLogger.FileFormatVersion);

            var writer = new BuildEventArgsWriter(binaryWriter);
            writer.Write(new BuildStartedEventArgs("Build started", helpKeyword: null));
            writer.Write(selectedMessage);
            writer.Write(excludedWarning);
            writer.Write(targetSkipped);
            writer.Write(new BuildFinishedEventArgs("Build finished", helpKeyword: null, succeeded: true));
            binaryWriter.Flush();
            decompressed.WriteByte((byte)BinaryLogRecordKind.EndOfFile);
            decompressed.Position = 0;

            var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(
                compressed,
                System.IO.Compression.CompressionLevel.Optimal,
                leaveOpen: true))
            {
                decompressed.CopyTo(gzip);
            }

            compressed.Position = 0;
            return compressed;
        }

        private static Stream CreateCulturePreambleStream(
            int fileFormatVersion = BinaryLogger.FileFormatVersion)
        {
            var framedRecords = new MemoryStream();
            var framedWriter = new BinaryWriter(framedRecords);
            var writer = new BuildEventArgsWriter(framedWriter);
            writer.Write(new BuildMessageEventArgs(
                "CurrentUICulture=en-US",
                helpKeyword: null,
                senderName: "BinaryLogger",
                importance: MessageImportance.Low));
            writer.Write(new BuildMessageEventArgs(
                "filtered message",
                helpKeyword: null,
                senderName: "Sender",
                importance: MessageImportance.Normal));
            framedWriter.Flush();
            framedRecords.WriteByte((byte)BinaryLogRecordKind.EndOfFile);
            framedRecords.Position = 0;

            var decompressed = new MemoryStream();
            var binaryWriter = new BinaryWriter(decompressed);
            binaryWriter.Write(fileFormatVersion);
            if (fileFormatVersion >= BinaryLogger.ForwardCompatibilityMinimalVersion)
            {
                binaryWriter.Write(fileFormatVersion);
                framedRecords.CopyTo(decompressed);
            }
            else
            {
                CopyRecordsWithoutLengths(framedRecords, binaryWriter);
            }

            binaryWriter.Flush();
            decompressed.Position = 0;

            var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(
                compressed,
                System.IO.Compression.CompressionLevel.Optimal,
                leaveOpen: true))
            {
                decompressed.CopyTo(gzip);
            }

            compressed.Position = 0;
            return compressed;
        }

        private static void CopyRecordsWithoutLengths(
            Stream framedRecords,
            BinaryWriter legacyWriter)
        {
            using var framedReader = new BinaryReader(framedRecords);

            while (true)
            {
                int recordKindValue = Serialization.Read7BitEncodedInt(framedReader);
                var recordKind = (BinaryLogRecordKind)recordKindValue;
                Serialization.Write7BitEncodedInt(legacyWriter, recordKindValue);

                if (recordKind == BinaryLogRecordKind.EndOfFile)
                {
                    return;
                }

                if (recordKind == BinaryLogRecordKind.String)
                {
                    legacyWriter.Write(framedReader.ReadString());
                    continue;
                }

                recordKind.Should().Be(
                    BinaryLogRecordKind.Message,
                    "the legacy culture test stream contains only strings and messages");

                int recordLength = Serialization.Read7BitEncodedInt(framedReader);
                byte[] record = framedReader.ReadBytes(recordLength);
                if (record.Length != recordLength)
                {
                    throw new EndOfStreamException();
                }

                legacyWriter.Write(record);
            }
        }

        private static BuildEventArgs CreateEvent(int i) => (i % 3) switch
        {
            0 => new BuildMessageEventArgs($"message {i} with a reasonably long payload so records span several bytes", "Help", "Sender", MessageImportance.Normal),
            1 => new BuildErrorEventArgs("Subcategory", $"CODE{i}", "File.cs", i + 1, i + 2, i + 3, i + 4, $"error message {i}", "Help", "Sender"),
            _ => new BuildWarningEventArgs("Subcategory", $"WARN{i}", "File.cs", i + 1, i + 2, i + 3, i + 4, $"warning message {i}", "Help", "Sender"),
        };

        private static (int recovered, bool truncated, Exception thrown) ReadAllEvents(byte[] recordBytes)
        {
            var memoryStream = new MemoryStream(recordBytes);
            var binaryReader = new BinaryReader(memoryStream);
            using var reader = new Logging.StructuredLogger.BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);

            int recovered = 0;
            Exception thrown = null;
            try
            {
                while (reader.Read() != null)
                {
                    recovered++;
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            return (recovered, reader.ReachedEndOfStreamPrematurely, thrown);
        }
    }
}
