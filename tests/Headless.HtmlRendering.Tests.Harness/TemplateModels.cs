// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;

namespace Tests.Templates;

public sealed record InvoiceLine(string Description, decimal Amount);

public sealed record InvoicePrintModel
{
    public required string Title { get; init; }

    public required string InvoiceNumber { get; init; }

    public required string CustomerName { get; init; }

    public required string PhoneNumber { get; init; }

    public required IReadOnlyList<InvoiceLine> Lines { get; init; }

    public PrintPageSize PageSize { get; init; } = PrintPageSize.A4;

    public PrintOrientation Orientation { get; init; } = PrintOrientation.Portrait;

    public string? CustomPageSize { get; init; }

    public string Margin { get; init; } = "12mm";

    public string FontFamily { get; init; } =
        "'Noto Sans Arabic', 'Segoe UI', Tahoma, Arial, system-ui, -apple-system, sans-serif";

    public string? CustomCss { get; init; } = ".amount { font-weight: 600; }";

    public string? Dir { get; init; }
}

public sealed record WelcomeEmailModel
{
    public required string Title { get; init; }

    public required string Preheader { get; init; }

    public required string RecipientName { get; init; }

    public required string AccountCode { get; init; }

    public required decimal Balance { get; init; }

    public required string ActionUrl { get; init; }

    public required string ActionText { get; init; }

    public EmailLayoutTheme? Theme { get; init; }
}

public sealed record TransactionalReceiptEmailModel
{
    public required string Title { get; init; }

    public required string Preheader { get; init; }

    public required string LogoUrl { get; init; }

    public required string LogoAlt { get; init; }

    public required string RecipientName { get; init; }

    public required string OrderNumber { get; init; }

    public required string VerificationCode { get; init; }

    public required decimal Subtotal { get; init; }

    public required decimal Total { get; init; }

    public required string ReceiptUrl { get; init; }

    public required string SupportEmail { get; init; }

    public EmailLayoutTheme? Theme { get; init; }
}

public interface IScopedGreetingService
{
    string Prefix { get; }
}

public sealed class ScopedGreetingService : IScopedGreetingService, IDisposable
{
    public string Prefix => "ScopedPrefix";

    public bool IsDisposed { get; private set; }

    public void Dispose() => IsDisposed = true;
}
