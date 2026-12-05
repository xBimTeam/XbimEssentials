using System;
using Xbim.Common;
using Xbim.Common.Metadata;
using Xbim.Common.Step21;
using Xbim.Ifc4;

namespace Xbim.IO.SQLite
{
    public static class IfcSchemaAccessors
    {
        public static XbimSchemaVersion GetVersion(string schema)
        {
            if (string.IsNullOrWhiteSpace(schema))
                return XbimSchemaVersion.Unsupported;
            if (schema.StartsWith("Ifc4x1", StringComparison.OrdinalIgnoreCase))
                return XbimSchemaVersion.Ifc4x1;
            if (schema.StartsWith("Ifc4x3", StringComparison.OrdinalIgnoreCase))
                return XbimSchemaVersion.Ifc4x3;
            if (schema.StartsWith("Ifc4", StringComparison.OrdinalIgnoreCase))
                return XbimSchemaVersion.Ifc4;
            if (schema.StartsWith("Ifc2x", StringComparison.OrdinalIgnoreCase))
                return XbimSchemaVersion.Ifc2X3;
            if (string.Equals(schema, "COBIE_EXPRESS", StringComparison.OrdinalIgnoreCase))
                return XbimSchemaVersion.Cobie2X4;
            return XbimSchemaVersion.Unsupported;
        }

        public static ExpressMetaData GetMetadata(string schema)
        {
            return GetMetadata(GetVersion(schema));
        }

        public static IEntityFactory GetEntityFactory(XbimSchemaVersion schema)
        {
            switch (schema)
            {
                case XbimSchemaVersion.Ifc4:
                    return new EntityFactoryIfc4();
                case XbimSchemaVersion.Ifc4x1:
                    return new EntityFactoryIfc4x1();
                case XbimSchemaVersion.Ifc4x3:
                    return new Ifc4x3.EntityFactoryIfc4x3Add2();
                case XbimSchemaVersion.Ifc2X3:
                    return new Ifc2x3.EntityFactoryIfc2x3();
                case XbimSchemaVersion.Cobie2X4:
                default:
                    throw new Exception("Schema of the file is not defined.");
            }
        }

        public static ExpressMetaData GetMetadata(XbimSchemaVersion version)
        {
            return ExpressMetaData.GetMetadata(GetEntityFactory(version));
        }
    }
}
