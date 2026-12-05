namespace Xbim.IO.SQLite.Exceptions
{
    public interface IModelError
    {
    }

    public class ActivationError : IModelError
    {
        public int EntityLabel { get; }
        public int Property { get; }
        public string Message { get; }

        protected internal ActivationError(int label, int property, string message)
        {
            EntityLabel = label;
            Property = property;
            Message = message;
        }

        public override bool Equals(object obj)
        {
            return obj is ActivationError error && error.EntityLabel == EntityLabel && error.Property == Property;
        }

        public override int GetHashCode() => EntityLabel;
    }
}
