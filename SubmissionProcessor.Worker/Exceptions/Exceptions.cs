public class NotFoundException : Exception
{
    public NotFoundException(string message):base(message){}
}

public class CheckSumMatchFailedException : Exception
{
    public CheckSumMatchFailedException(string message):base(message){}
}