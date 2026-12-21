using ArchivePasswordTestTool.Hashcat;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// hashcat 导出的一次性解析与缓存：同一归档只尝试导出一次；
    /// 导出抛异常（归档结构不可读等）时归一为 Unsupported，绝不把异常抛进执行主循环。
    /// </summary>
    internal sealed class GpuExportResolver
    {
        private readonly string archivePath;
        private bool resolved;
        private HashcatExport? cached;

        public GpuExportResolver(string archivePath)
        {
            this.archivePath = archivePath;
        }

        public HashcatExport Resolve(ArchiveInfo info)
        {
            if (!resolved)
            {
                resolved = true;
                try
                {
                    cached = HashcatExporter.TryExport(VolumeSet.CollectPaths(archivePath), info);
                }
                catch (Exception ex)
                {
                    cached = HashcatExport.Unsupported(HashcatUnsupportedReason.StructureUnreadable, ex.Message);
                }
            }

            return cached!;
        }
    }
}