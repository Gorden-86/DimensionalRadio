using DimensionalRadio.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DimensionalRadio.Core.Tests;

/// <summary>每个测试用独立数据库，跑完删掉。</summary>
internal sealed class TestDatabase : IDisposable
{
    public TestDatabase(bool seed = false)
    {
        FilePath = Path.Combine(Path.GetTempPath(), $"dr-test-{Guid.NewGuid():N}.db");
        Store = new LibraryStore(FilePath, seed);
    }

    public string FilePath { get; }
    public LibraryStore Store { get; }

    public void Dispose()
    {
        // SQLite 连接池会抓着文件句柄，不清掉删不掉。
        SqliteConnection.ClearAllPools();

        try
        {
            File.Delete(FilePath);
        }
        catch
        {
            // 临时目录里的残留不影响下一次测试。
        }
    }
}
