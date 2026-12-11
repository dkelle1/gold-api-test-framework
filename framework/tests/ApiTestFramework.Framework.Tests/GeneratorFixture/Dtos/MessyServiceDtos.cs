// Hand-written stand-ins for what NSwag generates from contracts/messy-service.json with its default
// settings (interface collection types, optional collections left null, "customer_name" ->
// "Customer_name"). The generated builders in Builders/MessyService compile against these.
namespace ApiTestFramework.Framework.Tests.GeneratorFixture.Dtos.MessyService;

public class BaseRequest
{
    public string Tenant_id { get; set; } = default!;
    public string? CorrelationId { get; set; }
}

public class CreateInvoiceRequest : BaseRequest
{
    public string? Id { get; set; }
    public string CustomerId { get; set; } = default!;
    public decimal Amount { get; set; }
    public string? DueDate { get; set; }
    public string? CurrencyCode { get; set; }
    public string? Customer_name { get; set; }
    public string? BillingAddress { get; set; }
    public string? _2fa_code { get; set; }
    public string? Status { get; set; }
    public int Priority { get; set; }
    public int Copies { get; set; }
    public string? Total { get; set; }
    public string? Website { get; set; }
    public IDictionary<string, string>? Metadata { get; set; }
    public ICollection<string>? Tags { get; set; }
    public ICollection<InvoiceLine>? Lines { get; set; }
    public Category? Category { get; set; }
    public Address? ShipTo { get; set; }
    public object? Payment { get; set; }
}

public class UpdateInvoiceRequest
{
    public decimal Amount { get; set; }
    public long AccountId { get; set; }
    public Category Category { get; set; } = default!;
    public InvoiceKind Kind { get; set; }
}

public class Category
{
    public string Name { get; set; } = default!;
    public Category Parent { get; set; } = default!;
}

public enum InvoiceKind
{
    Standard,
    Proforma
}

public class InvoiceLine
{
    public string? Sku { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public class Address
{
    public string? Street { get; set; }
    public string? City { get; set; }
}

public class PaymentRequest
{
    public string? Reference { get; set; }
    public Payment? Payment { get; set; }
}

public abstract class Payment;

public class CardPayment : Payment
{
    public string? CardNumber { get; set; }
}

public class BankPayment : Payment
{
    public string? Iban { get; set; }
}
