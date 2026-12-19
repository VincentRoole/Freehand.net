namespace Freehand.Core;

/// <summary>
/// 原子写入：先写入同目录的临时文件，再重命名覆盖目标，读取方永远不会看到写了一半的文件。
/// 目标被其他进程短暂占用（读取器、杀毒软件）时重试几次；最终失败则删除临时文件并抛出异常。
/// </summary>
internal static class AtomicFile
{
    /// <summary>把 <paramref name="raw"/> 原子性地写入 <paramref name="path"/>（目录必须已存在）。</summary>
    public static void Write(string path, byte[] raw)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, raw);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(20);
                }
            }
        }
        finally
        {
            // 移动成功后临时文件已不存在，这一步什么都不做；移动失败时不留下垃圾。
            File.Delete(temp);
        }
    }
}
