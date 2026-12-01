namespace Application.Common.Exceptions;

public sealed class QueryCapacityExceededException : Exception
{
    public QueryCapacityExceededException(string message)
        : base(message)
    {
    }
}
