namespace Parabellum.Domain.Enums;

public enum AccountType
{
    Checking = 1,
    Savings = 2,
    CreditCard = 3,
    Investment = 4,
    Loan = 5,
    Other = 99
}

public enum BillStatus
{
    Open = 1,
    Closed = 2,
    Overdue = 3,
    Paid = 4
}

public enum TransactionFlowType
{
    Expense = 1,
    Income = 2,
    InternalTransfer = 3,
    BillPayment = 4,
    Refund = 5,
    NonCashflow = 6
}

public enum TransactionStatus
{
    Pending = 1,
    Posted = 2
}

public enum CategorySource
{
    Pluggy = 1,
    Rule = 2,
    ManualNotion = 3,
    ManualCli = 4,
    Fallback = 5
}

public enum SyncRunStatus
{
    Running = 1,
    Succeeded = 2,
    Partial = 3,
    Failed = 4,
    Cancelled = 5
}

public enum SyncTriggerSource
{
    Schedule = 1,
    Cli = 2,
    Telegram = 3,
    Webhook = 4
}

public enum NotionEntityType
{
    Account = 1,
    Bill = 2,
    Transaction = 3,
    DailySummary = 4,
    Category = 5
}
