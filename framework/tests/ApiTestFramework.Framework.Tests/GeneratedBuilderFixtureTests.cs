using System.Globalization;
using ApiTestFramework.Framework.Tests.GeneratorFixture.Builders.MessyService;
using ApiTestFramework.Framework.Tests.GeneratorFixture.Builders.ModernService;
using ApiTestFramework.Framework.Tests.GeneratorFixture.Dtos.MessyService;
using FluentAssertions;
using NUnit.Framework;

namespace ApiTestFramework.Framework.Tests;

/// <summary>
/// The builders in GeneratorFixture/Builders are GENERATED from awkward contracts and compiled into
/// this assembly: that they compile is half of the test, what they produce is the other half.
/// </summary>
[TestFixture]
public class GeneratedBuilderFixtureTests
{
    [Test]
    public void Defaults_SatisfyTheConstraintsOfTheContract()
    {
        for (var i = 0; i < 50; i++)
        {
            var request = new CreateInvoiceRequestBuilder().Build();

            request.Amount.Should().BeInRange(0.5m, 50m);
            DateOnly.TryParseExact(request.DueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                .Should().BeTrue();
            request.Customer_name!.Length.Should().BeLessOrEqualTo(12);
            request.BillingAddress!.Length.Should().BeInRange(20, 40);
            request.Status.Should().BeOneOf("draft", "sent");
            request.Priority.Should().BeInRange(3, 7);
            request.Copies.Should().BeGreaterOrEqualTo(250);
            decimal.TryParse(request.Total, NumberStyles.Number, CultureInfo.InvariantCulture, out _).Should().BeTrue();
            Uri.IsWellFormedUriString(request.Website, UriKind.Absolute).Should().BeTrue();
        }
    }

    [Test]
    public void ValuesOnlyTheTestCanKnow_AreLeftUnset()
    {
        var request = new CreateInvoiceRequestBuilder().Build();

        request.CustomerId.Should().BeNull("ids of other entities come from the test");
        request.Tenant_id.Should().BeNull();
        request.Id.Should().BeNull("read-only: the server assigns it");
        request._2fa_code.Should().BeNull("a product rule says there is no default");
        request.ShipTo.Should().BeNull("optional nested objects stay null");
        request.Payment.Should().BeNull("a union has no default");
    }

    [Test]
    public void RecursiveSchema_DoesNotRecurseForever()
    {
        var request = new CreateInvoiceRequestBuilder().Build();

        request.Category.Should().NotBeNull();
        request.Category!.Name.Should().NotBeNullOrEmpty();
        request.Category.Parent.Should().BeNull();
    }

    [Test]
    public void Collections_CanBeFilledAlthoughTheDtoLeavesThemNull()
    {
        var request = new CreateInvoiceRequestBuilder()
            .AddTag("urgent")
            .AddLine(line => line.WithQuantity(3))
            .AddLine(new InvoiceLine { Sku = "X" })
            .WithMetadata(new Dictionary<string, string> { ["source"] = "test" })
            .Build();

        request.Tags.Should().Equal("urgent");
        request.Lines.Should().HaveCount(2);
        request.Lines!.First().Quantity.Should().Be(3);
        request.Lines!.First().Sku.Should().StartWith("SKU-", "a product rule from generator.json");
        request.Metadata.Should().ContainKey("source");

        new CreateInvoiceRequestBuilder().ClearLines().Build().Lines.Should().BeNull("clearing a null collection is a no-op");
    }

    [Test]
    public void NestedBuilders_AndTheEscapeHatch_Work()
    {
        var request = new CreateInvoiceRequestBuilder()
            .WithShipTo(address => address.WithCity("Gdansk"))
            .WithCategory(category => category.WithName("Books"))
            .WithPayment(new CardPayment { CardNumber = "4111" })
            .With(r => r.CustomerId = "c-1")
            .Build();

        request.ShipTo!.City.Should().Be("Gdansk");
        request.ShipTo.Street.Should().NotBeNullOrEmpty();
        request.Category!.Name.Should().Be("Books");
        request.Payment.Should().BeOfType<CardPayment>();
        request.CustomerId.Should().Be("c-1");
    }

    [Test]
    public void NamedUnion_IsATypedSetterWithoutDefault()
    {
        new PaymentRequestBuilder().Build().Payment.Should().BeNull();
        new PaymentRequestBuilder().WithPayment(new BankPayment { Iban = "PL00" }).Build().Payment
            .Should().BeOfType<BankPayment>();
    }

    [Test]
    public void EnumSchema_GetsARandomMember()
        => new UpdateInvoiceRequestBuilder().Build().Kind.Should().BeOneOf(InvoiceKind.Standard, InvoiceKind.Proforma);

    [Test]
    public void OpenApi31Contract_WithMappedTypes_ProducesTypedDefaults()
    {
        for (var i = 0; i < 50; i++)
        {
            var shipment = new CreateShipmentBuilder().Build();

            shipment.ShipmentReference.Should().NotBe(Guid.Empty);
            shipment.ExternalId.Should().BeNull();
            shipment.PickupDate.Should().Be(DateOnly.FromDateTime(DateTime.UtcNow));
            shipment.WeightKg.Should().BeInRange(0, 30);
            shipment.Parcels.Should().BeInRange(1, 4, "exclusive bounds 0 and 5");
            shipment.Channel.Should().Be("api", "const");
            shipment.Carrier.Should().NotBeNullOrEmpty();
            shipment.Comment.Should().BeNull("type: [string, 'null'] is optional");
            shipment.Recipient.Should().BeNull("anyOf [$ref, null] is optional");
        }

        new CreateShipmentBuilder().WithRecipient(r => r.WithEMail("a@b.c")).Build()
            .Recipient!.FullName.Should().NotBeNullOrEmpty();
    }
}
