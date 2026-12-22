using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Collections;
using Xunit;

namespace StructuredLogger.Tests
{
    public class ArrayDictionaryTests
    {
        // https://github.com/KirillOsenkov/MSBuildStructuredLog/issues/987
        [Fact]
        public async Task SortFromMultipleThreads()
        {
            const int threadCount = 4;
            const int entryCount = 800;
            const int rounds = 200;

            var random = new Random(42);
            var keys = Enumerable.Range(0, entryCount)
                .Select(i => $"Property{random.Next(1_000_000)}_{i}")
                .ToArray();
            var expected = keys
                .OrderBy(k => k, Comparer<string>.Default)
                .Select(k => new KeyValuePair<string, string>(k, "Value of " + k))
                .ToArray();

            for (int round = 0; round < rounds; round++)
            {
                var dictionary = new ArrayDictionary<string, string>(entryCount);
                foreach (var key in keys)
                {
                    dictionary.Add(key, "Value of " + key);
                }

                // Every thread reads the dictionary as soon as its own call to Sort() returns.
                using var barrier = new Barrier(threadCount);
                var tasks = Enumerable.Range(0, threadCount)
                    .Select(_ => Task.Factory.StartNew(
                        () =>
                        {
                            barrier.SignalAndWait();
                            dictionary.Sort();
                            return dictionary.ToArray();
                        },
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default));

                foreach (var actual in await Task.WhenAll(tasks))
                {
                    Assert.Equal(expected, actual);
                }
            }
        }

        [Fact]
        public void SortWhenNotFilledToCapacity()
        {
            var dictionary = new ArrayDictionary<string, string>(4);
            dictionary.Add("b", "2");
            dictionary.Add("a", "1");

            dictionary.Sort();

            var expected = new[]
            {
                new KeyValuePair<string, string>("a", "1"),
                new KeyValuePair<string, string>("b", "2")
            };
            Assert.Equal(expected, dictionary.ToArray());
        }
    }
}
