using CSiAPIv1;

namespace CsiMcp;

// Mirrors of CSI enums with identical member names and values. Tool signatures and template
// fields use these so the server can describe its tools without CSI's assembly installed.
// CsiApiTests keeps each mirror in sync with CSI.
#pragma warning disable CA1707 // Names match CSI's API and the published tool schema.
public enum Units
{
    lb_in_F = 1,
    lb_ft_F = 2,
    kip_in_F = 3,
    kip_ft_F = 4,
    kN_mm_C = 5,
    kN_m_C = 6,
    kgf_mm_C = 7,
    kgf_m_C = 8,
    N_mm_C = 9,
    N_m_C = 10,
    Ton_mm_C = 11,
    Ton_m_C = 12,
    kN_cm_C = 13,
    kgf_cm_C = 14,
    N_cm_C = 15,
    Ton_cm_C = 16,
}

public enum FrameType2D
{
    PortalFrame = 0,
    ConcentricBraced = 1,
    EccentricBraced = 2,
}

public enum FrameType3D
{
    OpenFrame = 0,
    PerimeterFrame = 1,
    BeamSlab = 2,
    FlatPlate = 3,
}
#pragma warning restore CA1707

internal static class CsiEnums
{
    internal static eUnits ToCsi(this Units value) => (eUnits)(int)value;
    internal static e2DFrameType ToCsi(this FrameType2D value) => (e2DFrameType)(int)value;
    internal static e3DFrameType ToCsi(this FrameType3D value) => (e3DFrameType)(int)value;
}
