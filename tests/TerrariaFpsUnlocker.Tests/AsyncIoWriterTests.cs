using System.Diagnostics;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public sealed class AsyncIoWriterTests : IDisposable
{
    private readonly string _tempDir;

    public AsyncIoWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "terraria-fps-asyncio-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void Append_PreservesOrderAndCoalescesConsecutiveWritesIntoSingleBatch()
    {
        string logPath = Path.Combine(_tempDir, "stub.log");
        using var writer = new AsyncIoWriter(capacity: 128, autoStart: false);

        const int lineCount = 64;
        for (int i = 0; i < lineCount; i++)
        {
            Assert.True(writer.TryEnqueueAppend(logPath, $"[INFO] line-{i}{Environment.NewLine}"));
        }

        writer.Start();
        Assert.True(writer.Flush(2000));

        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(lineCount, lines.Length);
        for (int i = 0; i < lineCount; i++)
        {
            Assert.Equal($"[INFO] line-{i}", lines[i]);
        }

        Assert.Equal(lineCount, writer.EnqueuedRecords);
        Assert.Equal(lineCount, writer.WrittenRecords);
        Assert.Equal(0, writer.DroppedRecords);
        Assert.Equal(0, writer.WriteErrors);
        Assert.Equal(1, writer.FlushBatches);
    }

    [Fact]
    public void AppendWithHeader_CreatesHeaderOnlyWhenFileIsNewOrEmpty()
    {
        string profilerCsv = Path.Combine(_tempDir, "profiler.csv");
        string slowCsv = Path.Combine(_tempDir, "profiler-slow.csv");
        string existingCsv = Path.Combine(_tempDir, "existing.csv");
        string emptyCsv = Path.Combine(_tempDir, "empty.csv");

        File.WriteAllText(existingCsv, "preexisting-header" + Environment.NewLine);
        File.WriteAllText(emptyCsv, string.Empty);

        using var writer = new AsyncIoWriter(capacity: 64, autoStart: true);

        // New file: two rows in quick succession + third row after flush
        Assert.True(writer.TryEnqueueAppend(profilerCsv, "row1" + Environment.NewLine, FrameProfiler.CsvHeader));
        Assert.True(writer.TryEnqueueAppend(profilerCsv, "row2" + Environment.NewLine, FrameProfiler.CsvHeader));
        Assert.True(writer.Flush(2000));
        Assert.True(writer.TryEnqueueAppend(profilerCsv, "row3" + Environment.NewLine, FrameProfiler.CsvHeader));
        Assert.True(writer.Flush(2000));

        Assert.Equal(new[] { FrameProfiler.CsvHeader, "row1", "row2", "row3" }, File.ReadAllLines(profilerCsv));

        // Header-only initialization (like profiler-slow.csv when no slow frames occurred yet), then append
        Assert.True(writer.TryEnqueueAppend(slowCsv, string.Empty, FrameProfiler.SlowCsvHeader));
        Assert.True(writer.Flush(2000));
        Assert.Equal(new[] { FrameProfiler.SlowCsvHeader }, File.ReadAllLines(slowCsv));

        Assert.True(writer.TryEnqueueAppend(slowCsv, "slow1" + Environment.NewLine, FrameProfiler.SlowCsvHeader));
        Assert.True(writer.Flush(2000));
        Assert.Equal(new[] { FrameProfiler.SlowCsvHeader, "slow1" }, File.ReadAllLines(slowCsv));

        // Pre-existing non-empty file must NOT get a duplicate header
        Assert.True(writer.TryEnqueueAppend(existingCsv, "appended-row" + Environment.NewLine, "should-not-appear"));
        Assert.True(writer.Flush(2000));
        Assert.Equal(new[] { "preexisting-header", "appended-row" }, File.ReadAllLines(existingCsv));

        // Pre-existing 0-byte file MUST get header once
        Assert.True(writer.TryEnqueueAppend(emptyCsv, "first-row" + Environment.NewLine, "empty-header"));
        Assert.True(writer.Flush(2000));
        Assert.Equal(new[] { "empty-header", "first-row" }, File.ReadAllLines(emptyCsv));
    }

    [Fact]
    public void WriteAll_OverwritesAndTruncatesBenchmarkSummaryJson()
    {
        string jsonPath = Path.Combine(_tempDir, "bench", "bench-summary.json");
        using var writer = new AsyncIoWriter(capacity: 32, autoStart: true);

        string firstJson = "{\"tag\":\"run-1\",\"avg_fps\":144.25,\"notes\":\"longer initial payload\"}\n";
        string secondJson = "{\"tag\":\"run-2\",\"avg_fps\":240.00}\n";

        Assert.True(writer.TryEnqueueWriteAll(jsonPath, firstJson));
        Assert.True(writer.Flush(2000));
        Assert.Equal(firstJson, File.ReadAllText(jsonPath));

        // Shorter overwrite must truncate cleanly without leaving trailing bytes from firstJson.
        Assert.True(writer.TryEnqueueWriteAll(jsonPath, secondJson));
        Assert.True(writer.Flush(2000));
        Assert.Equal(secondJson, File.ReadAllText(jsonPath));

        Assert.Equal(2, writer.EnqueuedRecords);
        Assert.Equal(2, writer.WrittenRecords);
        Assert.Equal(2, writer.FlushBatches);
    }

    [Fact]
    public void MultiFileInterleaving_WritesAllChannelsInOrderOnSingleWriterThread()
    {
        string logPath = Path.Combine(_tempDir, "stub.log");
        string csvPath = Path.Combine(_tempDir, "profiler.csv");
        string slowPath = Path.Combine(_tempDir, "profiler-slow.csv");
        string benchPath = Path.Combine(_tempDir, "bench-summary.json");

        using var writer = new AsyncIoWriter(capacity: 256, autoStart: false);

        for (int i = 0; i < 10; i++)
        {
            Assert.True(writer.TryEnqueueAppend(logPath, $"log-{i}{Environment.NewLine}"));
            Assert.True(writer.TryEnqueueAppend(csvPath, $"csv-{i}{Environment.NewLine}", "csv_hdr"));
            Assert.True(writer.TryEnqueueAppend(slowPath, $"slow-{i}{Environment.NewLine}", "slow_hdr"));
            Assert.True(writer.TryEnqueueWriteAll(benchPath, $"{{\"iter\":{i}}}"));
        }

        writer.Start();
        Assert.True(writer.Flush(2000));

        string[] logLines = File.ReadAllLines(logPath);
        string[] csvLines = File.ReadAllLines(csvPath);
        string[] slowLines = File.ReadAllLines(slowPath);

        Assert.Equal(10, logLines.Length);
        Assert.Equal(11, csvLines.Length);
        Assert.Equal(11, slowLines.Length);
        Assert.Equal("csv_hdr", csvLines[0]);
        Assert.Equal("slow_hdr", slowLines[0]);

        for (int i = 0; i < 10; i++)
        {
            Assert.Equal($"log-{i}", logLines[i]);
            Assert.Equal($"csv-{i}", csvLines[i + 1]);
            Assert.Equal($"slow-{i}", slowLines[i + 1]);
        }

        Assert.Equal("{\"iter\":9}", File.ReadAllText(benchPath));
        Assert.Equal(40, writer.WrittenRecords);
        Assert.Equal(0, writer.WriteErrors);
    }

    [Fact]
    public void RingOverflow_DropsCleanlyWithoutBlockingOrThrowingAndRecoversAfterDrain()
    {
        string logPath = Path.Combine(_tempDir, "overflow.log");
        using var writer = new AsyncIoWriter(capacity: 8, autoStart: false);
        Assert.Equal(8, writer.Capacity);

        int accepted = 0;
        int rejected = 0;
        for (int i = 0; i < 20; i++)
        {
            if (writer.TryEnqueueAppend(logPath, $"msg-{i}{Environment.NewLine}"))
            {
                accepted++;
            }
            else
            {
                rejected++;
            }
        }

        Assert.Equal(8, accepted);
        Assert.Equal(12, rejected);
        Assert.Equal(8, writer.EnqueuedRecords);
        Assert.Equal(12, writer.DroppedRecords);
        Assert.Equal(8, writer.PendingCount);

        writer.Start();
        Assert.True(writer.Flush(2000));

        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(8, lines.Length);
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal($"msg-{i}", lines[i]);
        }

        // After draining, ring slots are free again.
        Assert.True(writer.TryEnqueueAppend(logPath, $"recovered{Environment.NewLine}"));
        Assert.True(writer.Flush(2000));
        Assert.Equal("recovered", File.ReadAllLines(logPath)[^1]);
        Assert.Equal(9, writer.WrittenRecords);
    }

    [Fact]
    public void Flush_GuaranteesAllEnqueuedRecordsHitDiskBeforeReturning()
    {
        string logPath = Path.Combine(_tempDir, "flush-check.log");
        using var writer = new AsyncIoWriter(capacity: 64, autoStart: true);

        // Flush on idle/empty writer succeeds immediately.
        Assert.True(writer.Flush(500));

        for (int i = 0; i < 15; i++)
        {
            Assert.True(writer.TryEnqueueAppend(logPath, $"entry-{i}{Environment.NewLine}"));
            Assert.True(writer.Flush(2000));

            string[] lines = File.ReadAllLines(logPath);
            Assert.Equal(i + 1, lines.Length);
            Assert.Equal($"entry-{i}", lines[i]);
        }
    }

    [Fact]
    public void TransientAndInvalidPathErrors_IncrementWriteErrorsWithoutKillingWriterThread()
    {
        string validPath = Path.Combine(_tempDir, "valid.log");
        string lockedPath = Path.Combine(_tempDir, "locked.log");
        // Pointing at an existing directory guarantees an I/O / access failure on FileStream open.
        string directoryAsFilePath = _tempDir;

        using var writer = new AsyncIoWriter(capacity: 64, autoStart: true);

        // 1. Invalid path error followed immediately by a valid write.
        Assert.True(writer.TryEnqueueAppend(directoryAsFilePath, "bad-write" + Environment.NewLine));
        Assert.True(writer.TryEnqueueAppend(validPath, "after-invalid-path" + Environment.NewLine));
        Assert.True(writer.Flush(2000));

        Assert.Equal(1, writer.WriteErrors);
        Assert.Equal(1, writer.WrittenRecords);
        Assert.Equal(new[] { "after-invalid-path" }, File.ReadAllLines(validPath));

        // 2. Transient exclusive lock error, then recovery once the lock is released.
        using (new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(writer.TryEnqueueAppend(lockedPath, "blocked-write" + Environment.NewLine));
            Assert.True(writer.Flush(2000));
            Assert.Equal(2, writer.WriteErrors);
        }

        Assert.True(writer.TryEnqueueAppend(lockedPath, "unlocked-write" + Environment.NewLine));
        Assert.True(writer.Flush(2000));
        Assert.Equal(2, writer.WriteErrors);
        Assert.Equal(2, writer.WrittenRecords);
        Assert.Equal(new[] { "unlocked-write" }, File.ReadAllLines(lockedPath));
    }

    [Fact]
    public void Shutdown_DrainsRemainingRecordsIsIdempotentAndReturnsPromptly()
    {
        string logPath = Path.Combine(_tempDir, "shutdown.log");
        var writer = new AsyncIoWriter(capacity: 64, autoStart: true);

        for (int i = 0; i < 20; i++)
        {
            Assert.True(writer.TryEnqueueAppend(logPath, $"tail-{i}{Environment.NewLine}"));
        }

        var sw = Stopwatch.StartNew();
        Assert.True(writer.Shutdown(2000));
        sw.Stop();

        Assert.True(writer.IsShutdown);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Shutdown took {sw.ElapsedMilliseconds}ms");
        Assert.Equal(20, File.ReadAllLines(logPath).Length);

        // Enqueues after shutdown are rejected cleanly without throwing or incrementing WrittenRecords.
        Assert.False(writer.TryEnqueueAppend(logPath, "after-shutdown" + Environment.NewLine));
        Assert.False(writer.TryEnqueueWriteAll(logPath, "overwrite-after-shutdown"));

        // Repeated Shutdown / Dispose calls are idempotent and return promptly.
        sw.Restart();
        Assert.True(writer.Shutdown(1000));
        Assert.True(writer.Shutdown(1000));
        writer.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Repeated Shutdown took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void ConcurrentProducers_EnqueueWithoutLossWhenWithinCapacity()
    {
        string logPath = Path.Combine(_tempDir, "concurrent.log");
        using var writer = new AsyncIoWriter(capacity: 1024, autoStart: true);

        const int threadCount = 4;
        const int perThread = 100;
        var startGate = new ManualResetEventSlim(false);
        var threads = new Thread[threadCount];
        int enqueueFailures = 0;

        for (int t = 0; t < threadCount; t++)
        {
            int tid = t;
            threads[t] = new Thread(() =>
            {
                startGate.Wait();
                for (int i = 0; i < perThread; i++)
                {
                    if (!writer.TryEnqueueAppend(logPath, $"t{tid}-{i}{Environment.NewLine}"))
                    {
                        Interlocked.Increment(ref enqueueFailures);
                    }
                }
            });
            threads[t].Start();
        }

        startGate.Set();
        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(5000));
        }

        Assert.Equal(0, enqueueFailures);
        Assert.True(writer.Flush(3000));

        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(threadCount * perThread, lines.Length);
        Assert.Equal(threadCount * perThread, writer.EnqueuedRecords);
        Assert.Equal(threadCount * perThread, writer.WrittenRecords);
        Assert.Equal(0, writer.DroppedRecords);
        Assert.Equal(0, writer.WriteErrors);
    }

    [Fact]
    public void MutexGuardedAppends_SerializeConcurrentWritersToSameLogFile()
    {
        string logPath = Path.Combine(_tempDir, "stub.log");
        string mutexName = @"Local\TerrariaFpsUnlocker_Test_" + Guid.NewGuid().ToString("N");

        using var writerA = new AsyncIoWriter(capacity: 256, autoStart: true);
        using var writerB = new AsyncIoWriter(capacity: 256, autoStart: true);

        const int linesEach = 100;
        for (int i = 0; i < linesEach; i++)
        {
            Assert.True(writerA.TryEnqueueAppend(logPath, $"A-{i}{Environment.NewLine}", null, mutexName));
            Assert.True(writerB.TryEnqueueAppend(logPath, $"B-{i}{Environment.NewLine}", null, mutexName));
        }

        Assert.True(writerA.Flush(3000));
        Assert.True(writerB.Flush(3000));

        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(linesEach * 2, lines.Length);
        Assert.Equal(0, writerA.WriteErrors);
        Assert.Equal(0, writerB.WriteErrors);
    }
}
