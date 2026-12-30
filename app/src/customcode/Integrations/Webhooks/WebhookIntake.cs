namespace Closeveo;

using System;

public static class WebhookIntake
{
    public sealed class Result
    {
        public bool Ok;
        public string Message;

        public static Result Done(string message) => new Result { Ok = true, Message = message };

        public static Result Failed(string message) => new Result { Ok = false, Message = message };
    }
}
