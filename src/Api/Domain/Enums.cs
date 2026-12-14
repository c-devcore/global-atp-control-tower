namespace GlobalAtp.Api.Domain;

public enum Region
{
    APAC = 1,
    EMEA = 2,
    NA = 3
}

public enum SalesChannel
{
    DTC = 1,
    B2BWholesale = 2
}

public enum ShipmentStatus
{
    ConfirmedInTransit = 1,
    Delayed = 2,
    Arrived = 3,
    Cancelled = 4
}

public enum ReservationType
{
    Soft = 1,
    Hard = 2
}

public enum ReservationStatus
{
    Active = 1,
    Fulfilled = 2,
    Released = 3,
    Breached = 4
}

