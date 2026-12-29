// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashIn;

public enum DeliveryStatus
{
    /// <summary>
    /// Successfully placed a new delivery on the courier’s system.
    /// </summary>
    Scheduled = 0,

    /// <summary>
    /// The courier agent is in touch with your administration through provided contact
    /// info to pick up the package to be delivered.
    /// </summary>
    ContactingMerchant = 1,

    /// <summary>
    /// Courier agent is headed towards your pick up address to receive the package.
    /// </summary>
    PickingUp = 2,

    /// <summary>
    /// The courier agent picked up the package.
    /// </summary>
    CourierReceived = 3,

    /// <summary>
    /// The package is placed at the courier’s storage, pending client’s scheduling
    /// </summary>
    AtWarehouse = 4,

    /// <summary>
    /// Courier agent is out with your customer added on their list
    /// (not necessarily headed towards your client first).
    /// </summary>
    AgentOut = 5,

    /// <summary>
    /// The courier agent is currently headed towards your client.
    /// </summary>
    OnRoute = 6,

    /// <summary>
    /// The courier agent arrived at the customer’s address.
    /// </summary>
    AtCustomer = 7,

    /// <summary>
    /// Courier completed their task successfully.
    /// </summary>
    Delivered = 8,

    /// <summary>
    /// Customer / Merchant canceled courier’s delivery.
    /// </summary>
    Canceled = 9,

    /// <summary>
    /// Courier agent was not able to fulfill their task. For example, the customer
    /// was not at home, the customer refused to pay or did not have enough money,
    /// package was malformed.
    /// </summary>
    DeliveryFailed = 10,

    /// <summary>
    /// Courier is set to return the package back to you for exchange or a canceled delivery.
    /// </summary>
    ReturnScheduled = 11,

    /// <summary>
    /// Courier returned the package to you successfully.
    /// </summary>
    PackageReturned = 12,
}

public static class DeliveryStatusExtensions
{
    /// <summary>
    /// Converts a Paymob delivery status string to its <see cref="DeliveryStatus"/> value (case-insensitive).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is not a recognized delivery status.</exception>
    public static DeliveryStatus ToDeliveryStatus(this string status)
    {
        return TryToDeliveryStatus(status, out var result)
            ? result
            : throw new ArgumentOutOfRangeException(nameof(status), status, message: null);
    }

    /// <summary>
    /// Attempts to convert a Paymob delivery status string to a <see cref="DeliveryStatus"/> value without throwing
    /// on unrecognized or newly added Paymob statuses.
    /// </summary>
    public static bool TryToDeliveryStatus(this string? status, out DeliveryStatus result)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            result = default;
            return false;
        }

        switch (status.Trim().ToUpperInvariant())
        {
            case "SCHEDULED":
                result = DeliveryStatus.Scheduled;
                return true;
            case "CONTACTING MERCHANT":
                result = DeliveryStatus.ContactingMerchant;
                return true;
            case "PICKING UP":
                result = DeliveryStatus.PickingUp;
                return true;
            case "COURIER RECEIVED":
                result = DeliveryStatus.CourierReceived;
                return true;
            case "AT WAREHOUSE":
                result = DeliveryStatus.AtWarehouse;
                return true;
            case "AGENT OUT":
                result = DeliveryStatus.AgentOut;
                return true;
            case "ON ROUTE":
                result = DeliveryStatus.OnRoute;
                return true;
            case "AT CUSTOMER":
                result = DeliveryStatus.AtCustomer;
                return true;
            case "DELIVERED":
                result = DeliveryStatus.Delivered;
                return true;
            case "CANCELED":
                result = DeliveryStatus.Canceled;
                return true;
            case "DELIVERY FAILED":
                result = DeliveryStatus.DeliveryFailed;
                return true;
            case "RETURN SCHEDULED":
                result = DeliveryStatus.ReturnScheduled;
                return true;
            case "PACKAGE RETURNED":
                result = DeliveryStatus.PackageReturned;
                return true;
            default:
                result = default;
                return false;
        }
    }
}
