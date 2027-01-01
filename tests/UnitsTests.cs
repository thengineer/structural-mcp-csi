using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public sealed class UnitsTests
{
    private delegate int ReadUnits(ref eForce force, ref eLength length, ref eTemperature temperature);

    private static Mock<cSapModel> Model(int code, eForce force = default, eLength length = default, eTemperature temperature = default)
    {
        var model = new Mock<cSapModel>();
        model.Setup(m => m.GetPresentUnits_2(ref It.Ref<eForce>.IsAny, ref It.Ref<eLength>.IsAny, ref It.Ref<eTemperature>.IsAny))
            .Returns((ReadUnits)((ref eForce f, ref eLength l, ref eTemperature t) =>
            {
                (f, l, t) = (force, length, temperature);
                return code;
            }));
        return model;
    }

    [Fact]
    public void SeparateUnitsAreUsedWhenAvailable()
    {
        var model = Model(0, eForce.kN, eLength.mm, eTemperature.C);

        Assert.Equal(new ModelUnits("kN", "mm", "C"), CsiSession.ReadPresentUnits(model.Object, "Read"));
        model.Verify(m => m.GetPresentUnits(), Times.Never);
    }

    [Theory]
    [InlineData(eUnits.Ton_m_C, "tonf", "m", "C")]
    [InlineData(eUnits.lb_in_F, "lb", "inch", "F")]
    [InlineData(eUnits.kN_m_C, "kN", "m", "C")]
    public void CombinedUnitsAreUsedWhenSapRejectsSeparateUnits(eUnits combined, string force, string length, string temperature)
    {
        // SAP2000 27.1.0 returns -100 from GetPresentUnits_2.
        var model = Model(-100);
        model.Setup(m => m.GetPresentUnits()).Returns(combined);

        Assert.Equal(new ModelUnits(force, length, temperature), CsiSession.ReadPresentUnits(model.Object, "Read"));
    }

    [Fact]
    public void EveryCombinedSystemTranslatesToSeparateUnitNames()
    {
        foreach (eUnits combined in Enum.GetValues<eUnits>())
        {
            var units = CsiSession.SplitUnits(combined);
            Assert.NotNull(units);
            Assert.True(Enum.TryParse<eForce>(units.Force, out _), $"{combined}: force {units.Force}");
            Assert.True(Enum.TryParse<eLength>(units.Length, out _), $"{combined}: length {units.Length}");
            Assert.True(Enum.TryParse<eTemperature>(units.Temperature, out _), $"{combined}: temperature {units.Temperature}");
            Assert.True(GeometryFile.Metres(units.Length) > 0, $"{combined}: geometry cannot use {units.Length}");
        }
    }

    [Fact]
    public void OriginalErrorIsReportedWhenNeitherReadWorks()
    {
        var model = Model(-100);
        model.Setup(m => m.GetPresentUnits()).Returns((eUnits)0);

        var error = Assert.Throws<McpException>(() => CsiSession.ReadPresentUnits(model.Object, "Read present units"));
        Assert.Contains("-100", error.Message);
    }

    [Fact]
    public void UnitsAreSetAndReadBack()
    {
        var model = new Mock<cSapModel>();
        var present = eUnits.kip_in_F;
        model.Setup(m => m.SetPresentUnits(It.IsAny<eUnits>())).Callback<eUnits>(units => present = units).Returns(0);
        model.Setup(m => m.GetPresentUnits()).Returns(() => present);
        CsiSession.SetUnits(model.Object, eUnits.kN_m_C);
        Assert.Equal(eUnits.kN_m_C, present);
    }

    [Fact]
    public void UnitsTheProgramDoesNotTakeAreAnError()
    {
        var model = new Mock<cSapModel>();
        model.Setup(m => m.SetPresentUnits(It.IsAny<eUnits>())).Returns(0);
        model.Setup(m => m.GetPresentUnits()).Returns(eUnits.kip_in_F);
        Assert.StartsWith("readback_mismatch:", Assert.Throws<McpException>(() => CsiSession.SetUnits(model.Object, eUnits.kN_m_C)).Message);
        Assert.StartsWith("invalid_input:", Assert.Throws<McpException>(() => CsiSession.SetUnits(model.Object, (eUnits)99)).Message);
    }
}
