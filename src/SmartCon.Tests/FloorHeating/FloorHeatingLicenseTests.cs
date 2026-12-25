using System.IO;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Модульные тесты контракта оффлайн-лицензирования Ed25519 и поведения
/// <see cref="NativeFloorHeatingBridge"/> с поддержкой старой и новой DLL.
/// </summary>
public sealed class FloorHeatingLicenseTests
{
    [Theory]
    [InlineData("LICENSE_REQUIRED", true)]
    [InlineData("LICENSE_REQUIRED: файл отсутствует", true)]
    [InlineData("LICENSE_INVALID_FORMAT: плохой формат", true)]
    [InlineData("LICENSE_INVALID_SIGNATURE: подпись неверна", true)]
    [InlineData("LICENSE_INVALID_HWID: чужой компьютер", true)]
    [InlineData("LICENSE_INVALID_PRODUCT: другой продукт", true)]
    [InlineData("LICENSE_EXPIRED: срок истёк", true)]
    [InlineData("LICENSE_CLOCK_ROLLBACK: откат часов", true)]
    [InlineData("LICENSE_INTEGRITY_ERROR", true)]
    [InlineData("INVALID_JSON: синтаксис", false)]
    [InlineData("NATIVE_UNAVAILABLE", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LicenseErrorCodes_ClassifyAndExtractCorrectly(string? error, bool expectedIsLicense)
    {
        Assert.Equal(expectedIsLicense, FhLicenseErrorCodes.IsLicenseError(error));
        if (expectedIsLicense)
        {
            var code = FhLicenseErrorCodes.ExtractCode(error);
            Assert.NotNull(code);
            Assert.StartsWith("LICENSE_", code);
        }
    }

    [Fact]
    public void LicenseErrorCodes_ExtractCodeAndDetail_SplitsAtFirstColon()
    {
        const string raw = "LICENSE_EXPIRED: Срок действия истёк (2026-12-23T00:00:00Z)";
        Assert.Equal("LICENSE_EXPIRED", FhLicenseErrorCodes.ExtractCode(raw));
        Assert.Equal("Срок действия истёк (2026-12-23T00:00:00Z)", FhLicenseErrorCodes.ExtractDetail(raw));
    }

    [Fact]
    public void NativeBridge_GetLicenseStatus_ReturnsConsistentStateForLoadedDll()
    {
        var ok = NativeFloorHeatingBridge.TryGetLicenseStatus(out var status, out var error);

        Assert.True(ok, error);
        Assert.NotNull(status);
        Assert.Equal(NativeFloorHeatingBridge.SupportsLicensing, status!.SupportsLicensing);
        if (!status.SupportsLicensing)
        {
            // Переходный режим для старой DLL без экспортов agk_fh_license_*.
            Assert.True(status.Active);
        }
    }

    [Fact]
    public void NativeBridge_RealDll_RequestAndInvalidActivation_EnforcesLicenseContract()
    {
        Assert.True(NativeFloorHeatingBridge.SupportsLicensing, "Ожидается боевая agk_fh_core.dll с экспортами agk_fh_license_*.");

        var reqOk = NativeFloorHeatingBridge.TryGetLicenseRequest("2.1.0", out var req, out var reqErr);
        Assert.True(reqOk, reqErr);
        Assert.NotNull(req);
        Assert.True(req!.Success);
        Assert.StartsWith("SC-REQ-", req.RequestCode);
        Assert.Equal(64, req.Hwid.Length);

        var tempKeyPath = Path.Combine(Path.GetTempPath(), "smartcon_fh_test_" + Guid.NewGuid().ToString("N") + ".key");
        try
        {
            var stOk = NativeFloorHeatingBridge.TryGetLicenseStatus(out var stMissing, out var stErr, tempKeyPath);
            Assert.True(stOk, stErr);
            Assert.NotNull(stMissing);
            Assert.False(stMissing!.Active);
            Assert.Equal(FhLicenseErrorCodes.Required, stMissing.Error);

            var badActOk = NativeFloorHeatingBridge.TryActivateLicense("NOT-A-VALID-KEY", out var badStatus, out var badErr, tempKeyPath);
            Assert.False(badActOk);
            Assert.NotNull(badErr);
            Assert.Equal(FhLicenseErrorCodes.InvalidFormat, FhLicenseErrorCodes.ExtractCode(badErr));
            Assert.False(File.Exists(tempKeyPath));
            Assert.NotNull(badStatus);
            Assert.False(badStatus!.Active);
            Assert.False(string.IsNullOrWhiteSpace(badStatus.Detail));
        }
        finally
        {
            if (File.Exists(tempKeyPath))
                File.Delete(tempKeyPath);
        }
    }

    [Fact]
    public void DiagnosticLocalizer_RestoresRussianTextForEmptyStealthMessages()
    {
        var diag = new FhDiagnostic(FhDiagnosticSeverity.Warning, "PORTAL_SPAN_TOO_NARROW", string.Empty, MeasuredValue: 600, LimitValue: 750);
        var localized = FloorHeatingDiagnosticLocalizer.LocalizeDiagnostic(diag);
        Assert.Contains("дверного проёма", localized);
        Assert.Contains("600", localized);

        var integrity = FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(FhLicenseErrorCodes.IntegrityError);
        Assert.Contains("agk_fh_core.dll", integrity);
    }
}
