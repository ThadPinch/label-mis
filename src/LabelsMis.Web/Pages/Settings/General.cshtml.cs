using System.ComponentModel.DataAnnotations;
using LabelsMis.Domain.Estimating;
using LabelsMis.Infrastructure.Identity;
using LabelsMis.Web.Services.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LabelsMis.Web.Pages.Settings;

[Authorize(Roles = AppRoles.Admin)]
public class GeneralModel(GeneralSettingsService generalSettings) : PageModel
{
    private static readonly string[] AllowedLogoTypes =
        ["image/png", "image/jpeg", "image/gif"];
    private const long MaxLogoBytes = 2 * 1024 * 1024; // 2 MB

    [BindProperty] public GeneralSettingsPageInput Input { get; set; } = new();

    [BindProperty]
    [Display(Name = "Logo")]
    public IFormFile? LogoUpload { get; set; }

    public string? LogoDataUri { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var settings = await generalSettings.GetOrCreateAsync(cancellationToken);
        Input = new GeneralSettingsPageInput
        {
            CompanyName = settings.CompanyName,
            AddressLine1 = settings.AddressLine1,
            AddressLine2 = settings.AddressLine2,
            City = settings.City,
            State = settings.State,
            Zip = settings.Zip,
            Phone = settings.Phone,
            Email = settings.Email,
            Website = settings.Website,
            TermsText = settings.TermsText,
            TaxRatePercent = settings.TaxRate * 100m,
            DefaultMarginPercent = PricingMath.MarkupToMarginPercent(settings.DefaultMarkupPct),
            LocalDeliveryFee = settings.LocalDeliveryFee
        };
        CarrierCostMultiplier = settings.CarrierCostMultiplier;
        UpsMinimumCharge = settings.UpsMinimumCharge;
        LogoDataUri = BuildLogoDataUri(settings.LogoBytes, settings.LogoContentType);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (LogoUpload is not null)
        {
            if (!AllowedLogoTypes.Contains(LogoUpload.ContentType))
            {
                ModelState.AddModelError(nameof(LogoUpload), "Logo must be a PNG, JPEG, or GIF image.");
            }
            else if (LogoUpload.Length > MaxLogoBytes)
            {
                ModelState.AddModelError(nameof(LogoUpload), "Logo must be 2 MB or smaller.");
            }
        }

        if (!ModelState.IsValid)
        {
            await ReloadLogoAsync(cancellationToken);
            return Page();
        }

        // Compare against the stored markup so re-saving the displayed margin keeps it exact.
        var current = await generalSettings.GetOrCreateAsync(cancellationToken);
        await generalSettings.UpdateAsync(new GeneralSettingsFormInput(
            Input.CompanyName,
            Input.AddressLine1,
            Input.AddressLine2,
            Input.City,
            Input.State,
            Input.Zip,
            Input.Phone,
            Input.Email,
            Input.Website,
            Input.TermsText,
            Input.TaxRatePercent / 100m,
            PricingMath.MarginPercentToMarkup(Input.DefaultMarginPercent, current.DefaultMarkupPct)), cancellationToken);
        // The multiplier is edited on Setup → Shipping carrier; this page only shows it.
        await generalSettings.UpdateShippingBillingAsync(
            Input.LocalDeliveryFee, current.CarrierCostMultiplier, current.UpsMinimumCharge, cancellationToken);

        if (LogoUpload is not null)
        {
            using var stream = new MemoryStream();
            await LogoUpload.CopyToAsync(stream, cancellationToken);
            await generalSettings.SetLogoAsync(stream.ToArray(), LogoUpload.ContentType, cancellationToken);
        }

        TempData["GeneralStatus"] = "General settings saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveLogoAsync(CancellationToken cancellationToken)
    {
        await generalSettings.ClearLogoAsync(cancellationToken);
        TempData["GeneralStatus"] = "Logo removed.";
        return RedirectToPage();
    }

    /// <summary>Shown only: the multiplier and the UPS minimum are edited on Setup → Shipping carrier.</summary>
    public decimal CarrierCostMultiplier { get; private set; } = Domain.Shipping.ShippingBillingSettings.DefaultCarrierCostMultiplier;

    public decimal UpsMinimumCharge { get; private set; } = Domain.Shipping.ShippingBillingSettings.DefaultUpsMinimumCharge;

    private async Task ReloadLogoAsync(CancellationToken cancellationToken)
    {
        var settings = await generalSettings.GetAsync(cancellationToken);
        LogoDataUri = BuildLogoDataUri(settings?.LogoBytes, settings?.LogoContentType);
        CarrierCostMultiplier = settings?.CarrierCostMultiplier ?? CarrierCostMultiplier;
        UpsMinimumCharge = settings?.UpsMinimumCharge ?? UpsMinimumCharge;
    }

    private static string? BuildLogoDataUri(byte[]? bytes, string? contentType)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        var type = string.IsNullOrWhiteSpace(contentType) ? "image/png" : contentType;
        return $"data:{type};base64,{Convert.ToBase64String(bytes)}";
    }
}

public class GeneralSettingsPageInput
{
    [Required, StringLength(200)]
    [Display(Name = "Company name")]
    public string CompanyName { get; set; } = string.Empty;

    [StringLength(200)]
    [Display(Name = "Address line 1")]
    public string? AddressLine1 { get; set; }

    [StringLength(200)]
    [Display(Name = "Address line 2")]
    public string? AddressLine2 { get; set; }

    [StringLength(100)]
    [Display(Name = "City")]
    public string? City { get; set; }

    [StringLength(100)]
    [Display(Name = "State")]
    public string? State { get; set; }

    [StringLength(20)]
    [Display(Name = "ZIP")]
    public string? Zip { get; set; }

    [StringLength(50)]
    [Display(Name = "Phone")]
    public string? Phone { get; set; }

    [StringLength(200)]
    [EmailAddress]
    [Display(Name = "Email")]
    public string? Email { get; set; }

    [StringLength(200)]
    [Display(Name = "Website")]
    public string? Website { get; set; }

    [StringLength(2000)]
    [Display(Name = "Estimate terms text")]
    public string? TermsText { get; set; }

    [Range(0, 100)]
    [Display(Name = "Sales tax rate (%)")]
    public decimal TaxRatePercent { get; set; } = 8.25m;

    /// <summary>Gross margin on price as a percent; stored as the markup-on-cost fraction via
    /// <see cref="PricingMath"/> (35.5% margin ⇔ 0.55 markup, the entity's fallback).</summary>
    [Range(0, PricingMath.MaxFormMarginPercent)]
    [Display(Name = "Default margin %")]
    public decimal DefaultMarginPercent { get; set; } = PricingMath.MarkupToMarginPercent(Domain.Entities.GeneralSettings.DefaultMarkupPctFallback);

    [Range(0, 100000)]
    [Display(Name = "Local delivery fee")]
    public decimal LocalDeliveryFee { get; set; } = Domain.Shipping.ShippingBillingSettings.DefaultLocalDeliveryFee;

}
