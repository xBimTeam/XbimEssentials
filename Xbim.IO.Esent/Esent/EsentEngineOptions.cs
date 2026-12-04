using System;

namespace Xbim.IO.Esent
{
    public class EsentEngineOptions
    {
        /// <summary>
        /// The defauylt version for newly created Esent models
        /// </summary>
        public EngineFormatVersion FormatVersion { get; set; } = EngineFormatVersion.Default;

        /// <summary>
        /// When true, a model opened with <see cref="XbimDBAccess.Read"/> leaves its .xbim file unchanged: its bytes and
        /// its last write time stay as they were. Entity edits and geometry writes on such a model then fail with a clear
        /// message; open the model with <see cref="XbimDBAccess.ReadWrite"/> to edit it or create its geometry.
        /// <para>
        /// When false (the default), <see cref="XbimDBAccess.Read"/> keeps its earlier behaviour: Esent attaches the file
        /// for writing, which updates its header and last write time on every open, and entity edits and geometry writes
        /// still succeed (a warning is logged when they happen). A file that can't be written (read-only attribute, folder
        /// or media) is opened read-only in either case.
        /// </para>
        /// <para>
        /// The setting has no effect on <see cref="XbimDBAccess.ReadWrite"/> and <see cref="XbimDBAccess.Exclusive"/>.
        /// </para>
        /// </summary>
        public bool StrictReadOnly { get; set; }
    }
}
