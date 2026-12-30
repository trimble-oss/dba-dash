namespace DBADash.Timeline
{
    /// <summary>How a run of a job went, as SQL Server Agent's history has it</summary>
    public enum RunStatus
    {
        Failed = 0,
        Succeeded = 1,
        Retry = 2,
        Cancelled = 3,
        InProgress = 4,

        /// <summary>Not a run that happened: when a schedule is expected to run the job (the job timeline's plan mode)</summary>
        Predicted = 5
    }
}
