using System.ComponentModel.DataAnnotations;
using LabelsMis.Domain.Enums;
using LabelsMis.Web.Pages.Shared;
using LabelsMis.Web.Services.Shipping;

namespace LabelsMis.Web.Pages.ShippingMethods;

public class ShippingMethodFormInput
{
    [Required]
    public string Name { get; set; } = string.Empty;

    [Display(Name = "Method type")]
    public ShippingMethodType MethodType { get; set; } = ShippingMethodType.Delivery;

    [Range(0, 999999)]
    public decimal Price { get; set; }

    [Display(Name = "Requires shipping address")]
    public bool RequiresAddress { get; set; } = true;

    [StringLength(Domain.Entities.ShippingMethod.NotesMaxLength)]
    [Display(Name = "Notes")]
    public string? Notes { get; set; }

    [Display(Name = "Needs a shipment record (packages, tracking, carrier cost)")]
    public bool RequiresShipmentRecord { get; set; }

    /// <summary>Which carrier ships it (carrier methods). Blank = not said.</summary>
    [Display(Name = "Carrier")]
    public Carrier? Carrier { get; set; }

    /// <summary>Which UPS service a UPS method means (Worldwide Express code). Blank = any.</summary>
    [Display(Name = "UPS service")]
    [StringLength(Domain.Entities.ShippingMethod.UpsServiceCodeMaxLength)]
    public string? UpsServiceCode { get; set; }

    public ShippingMethodForm ToForm() => new(Name, MethodType, Price, RequiresAddress, Notes, RequiresShipmentRecord, Carrier, UpsServiceCode);

    public static ShippingMethodFormInput FromEntity(Domain.Entities.ShippingMethod method) => new()
    {
        Name = method.Name,
        MethodType = method.MethodType,
        Price = method.Price,
        RequiresAddress = method.RequiresAddress,
        Notes = method.Notes,
        RequiresShipmentRecord = method.RequiresShipmentRecord,
        Carrier = method.Carrier,
        UpsServiceCode = method.UpsServiceCode
    };

    public static ShippingMethodFormInput ForDuplicate(Domain.Entities.ShippingMethod method)
    {
        var input = FromEntity(method);
        input.Name = MasterDataDuplicateHelper.DuplicateCode(method.Name);
        return input;
    }
}
