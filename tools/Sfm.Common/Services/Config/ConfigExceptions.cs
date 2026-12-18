namespace Sfm.Common.Services.Config;

public sealed class ConfigUsageException : Exception
{
    public ConfigUsageException(string message) : base(message)
    {
    }

    public ConfigUsageException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public sealed class ConfigQueryException : Exception
{
    public ConfigQueryException(string message) : base(message)
    {
    }
}
