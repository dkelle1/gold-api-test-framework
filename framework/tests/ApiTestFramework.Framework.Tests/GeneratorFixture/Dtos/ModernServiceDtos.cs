// Hand-written DTOs for contracts/modern-service.yaml: PascalCase names and strong CLR types,
// which is why the fixture's generator.json sets "propertyNaming": "PascalCase" and "typeMappings".
namespace ApiTestFramework.Framework.Tests.GeneratorFixture.Dtos.ModernService;

public class CreateShipment
{
    public Guid ShipmentReference { get; set; }
    public Guid? ExternalId { get; set; }
    public DateOnly? PickupDate { get; set; }
    public double WeightKg { get; set; }
    public int Parcels { get; set; }
    public string? Comment { get; set; }
    public string? Channel { get; set; }
    public string Carrier { get; set; } = default!;
    public Recipient? Recipient { get; set; }
}

public class Recipient
{
    public string FullName { get; set; } = default!;
    public string? EMail { get; set; }
}
