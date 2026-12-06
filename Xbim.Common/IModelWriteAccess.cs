namespace Xbim.Common
{
    /// <summary>
    /// Implemented by models whose storage may refuse writes, for example a database file opened read-only.
    /// Use <see cref="ModelWriteAccessExtensions.CanWrite(IModel)"/> rather than this interface directly.
    /// </summary>
    public interface IModelWriteAccess
    {
        /// <summary>
        /// True if entity edits and geometry writes on the model would be accepted by its storage
        /// </summary>
        bool CanWrite { get; }
    }

    /// <summary>
    /// Asks a model whether its storage accepts writes
    /// </summary>
    public static class ModelWriteAccessExtensions
    {
        /// <summary>
        /// True if entity edits (<see cref="IModel.BeginTransaction(string)"/>) and geometry writes
        /// (<see cref="Geometry.IGeometryStore.BeginInit"/>) on the model would be accepted by its storage. Models that
        /// don't say (memory models, and models of other providers) are taken to accept them.
        /// <para>
        /// Unlike <c>CanEdit</c> of the database models, which reflects the access mode requested, this reflects what
        /// the storage allows: an Esent model opened with <c>XbimDBAccess.Read</c> accepts writes unless
        /// <c>EsentEngineOptions.StrictReadOnly</c> is set or its file can't be written.
        /// </para>
        /// </summary>
        public static bool CanWrite(this IModel model)
        {
            return !(model is IModelWriteAccess access) || access.CanWrite;
        }
    }
}
