namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>Stored as lowercase text (<c>pending</c>, <c>accepted</c>, <c>declined</c>, <c>expired</c>).</summary>
public enum HandoverStatus
{
    Pending,
    Accepted,
    Declined,
    Expired,
}

/// <summary>Stored as lowercase text (<c>person</c>, <c>unit</c>).</summary>
public enum HandoverTargetKind
{
    Person,
    Unit,
}
