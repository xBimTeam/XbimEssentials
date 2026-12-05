namespace Xbim.IO
{
    /// <summary>
    /// Enumeration indicating the type of model structure hosting the underlying model
    /// </summary>
    public enum XbimModelType: byte
    {
        EsentModel,
        MemoryModel,
        /// <summary>A temporary SQLite-backed model.</summary>
        SqliteModel
    }
}
