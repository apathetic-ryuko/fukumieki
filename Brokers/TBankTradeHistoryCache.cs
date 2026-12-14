using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Google.Protobuf;
using Tinkoff.InvestApi.V1;

namespace Fukumieki;

internal sealed class TBankTradeHistoryCache(string directory)
{
    private const int Version = 4;
    private readonly string _generationPath = directory + ".generation";
    private readonly Guid? _generation = ReadGeneration(directory + ".generation");

    internal sealed record Snapshot(DateOnly FirstDay, DateTimeOffset SavedThrough, OperationItem[] Operations);

    public Snapshot? Read(string account)
    {
        try
        {
            if (!IsCurrentGeneration()) return null;
            using var file = OpenRead(PathFor(AccountHash(account)));
            if (ReadHeader(file) is not { } header) return null;
            var operations = GetOperationsByCursorResponse.Parser.ParseFrom(file).Items.ToArray();
            return new Snapshot(header.FirstDay, header.SavedThrough, operations);
        }
        catch (Exception error) when (IsCacheError(error))
        {
            return null;
        }
    }

    public void Save(string account, Snapshot snapshot)
    {
        try
        {
            WithWriteLock(() =>
            {
                if (!IsCurrentGeneration()) return;
                var path = PathFor(AccountHash(account));
                if (ReadSavedThrough(path) > snapshot.SavedThrough) return;
                var response = new GetOperationsByCursorResponse();
                response.Items.AddRange(snapshot.Operations);
                LocalSettingsStore.WriteAtomically(path, file =>
                {
                    using var header = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                    header.Write(Version);
                    header.Write(snapshot.FirstDay.DayNumber);
                    header.Write(snapshot.SavedThrough.UtcTicks);
                    header.Write(response.CalculateSize());
                    header.Flush();
                    response.WriteTo(file);
                });
            });
        }
        catch (Exception error) when (IsCacheError(error))
        {
            // The in-memory history is still available for the current session.
        }
    }

    public void Clear()
    {
        WithWriteLock(() =>
        {
            // Sessions opened before credential removal must not recreate the deleted cache.
            LocalSettingsStore.WriteAtomically(_generationPath, file => file.Write(Guid.NewGuid().ToByteArray()));
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    if (IsHistoryFile(Path.GetFileName(path))) File.Delete(path);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // This profile has never saved any calendar history.
            }
        });
    }

    private void WithWriteLock(Action action)
    {
        using var mutex = new Mutex(false, $"Fukumieki.TBank.Trades.{AccountHash(Path.GetFullPath(directory))}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("The trade history cache is busy.");
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The mutex is now owned by this writer.
        }

        try
        {
            action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private bool IsCurrentGeneration() => _generation is { } generation && generation == ReadGeneration(_generationPath);

    private static Guid? ReadGeneration(string path)
    {
        try
        {
            using var file = OpenRead(path);
            Span<byte> bytes = stackalloc byte[16];
            file.ReadExactly(bytes);
            return file.ReadByte() == -1 ? new Guid(bytes) : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Guid.Empty;
        }
        catch (Exception error) when (IsCacheError(error))
        {
            return null;
        }
    }

    private static bool IsHistoryFile(string name)
    {
        var parts = name.Split('.');
        if (parts.Length is not (2 or 4) || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) ||
            !parts[1].Equals("bin", StringComparison.OrdinalIgnoreCase)) return false;
        return parts.Length == 2 || (Guid.TryParseExact(parts[2], "N", out _) &&
            parts[3].Equals("tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static DateTimeOffset? ReadSavedThrough(string path)
    {
        try
        {
            using var file = OpenRead(path);
            return ReadHeader(file)?.SavedThrough;
        }
        catch (Exception error) when (IsCacheError(error))
        {
            return null;
        }
    }

    private static (DateOnly FirstDay, DateTimeOffset SavedThrough)? ReadHeader(Stream file)
    {
        using var header = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (header.ReadInt32() != Version) return null;
        var firstDay = DateOnly.FromDayNumber(header.ReadInt32());
        var savedThrough = new DateTimeOffset(header.ReadInt64(), TimeSpan.Zero);
        var size = header.ReadInt32();
        return size == file.Length - file.Position ? (firstDay, savedThrough) : null;
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    private static string AccountHash(string account) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)));
    private string PathFor(string hash) => Path.Combine(directory, $"{hash}.bin");
    private static bool IsCacheError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException;
}
