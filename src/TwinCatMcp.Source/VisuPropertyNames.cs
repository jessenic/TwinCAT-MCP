namespace TwinCatMcp.Source;

/// <summary>
/// Names for visualization element properties. A property Id is the CRC-32 (IEEE, UTF-8) of the element function
/// block's member path, so a path is recognised by hashing it. The list holds the paths found in TwinCAT's element
/// descriptions (Visual Elements\profiles\...\description) that match properties actually used in 185 project
/// visualizations; library strings are not used, because across hundreds of thousands of them CRC-32 collisions
/// produce plausible-looking false names. Properties not listed here are shown and edited by Id.
/// </summary>
public static class VisuPropertyNames
{
    // Declared first: static fields initialise in order, and the name table below hashes with it.
    private static readonly uint[] Table = BuildTable();

    private static readonly string[] Paths =
    [
        "_pstTextId",
        "_pstTooltipId",
        "Columns",
        "DataArray",
        "FirstRowIndex",
        "m_Arrow.AngleRange",
        "m_Arrow.ArrowType",
        "m_Arrow.bAdditionalArrow",
        "m_Arrow.dwArrowColor",
        "m_Arrow.iArrowEnd",
        "m_Arrow.iArrowStart",
        "m_Background",
        "m_Background.m_bOptimizedBackgroundDrawing",
        "m_Background.m_stBitmapID",
        "m_Bar",
        "m_Bar.BarOrientation",
        "m_Bar.DiagramType",
        "m_Bar.DiagramTypeVertical",
        "m_Bar.RunningDirectionHorizontal",
        "m_Bar.RunningDirectionVertical",
        "m_Bar.xBarOptimumSize",
        "m_bClip",
        "m_bClipFrame",
        "m_bClipGroupBox",
        "m_bColorChange",
        "m_bDeactivateBackgroundDrawing",
        "m_bDrawFrame",
        "m_BitmapInfo.m_bTransparent",
        "m_BitmapInfo.m_dwTransparentColor",
        "m_BitmapInfo.m_eHorizontalAlignment",
        "m_BitmapInfo.m_eVerticalAlignment",
        "m_BitmapInfo.m_nIsotropicType",
        "m_BitmapInfo.m_stStaticID",
        "m_BitmapInfo.m_stStaticIDOFF",
        "m_BitmapInfo.m_stStaticIDON",
        "m_bMoveComplete",
        "m_bShowFrame",
        "m_bTapFalse",
        "m_bTransparent",
        "m_bUseGradient",
        "m_Colors.bBarBackground",
        "m_Colors.ColorAreas",
        "m_Colors.dwBarColor",
        "m_Colors.dwFrameColor",
        "m_dwFillColor",
        "m_dwTransparentColor",
        "m_Elements.RadioButtonArea",
        "m_ElemType",
        "m_eVerticalAlignment",
        "m_GradientData",
        "m_iAngle",
        "m_iFirstRowIndex",
        "m_iIndexTabWidth",
        "m_iLine",
        "m_iRowheight",
        "m_Labels.Font",
        "m_Labels.Font.CharSet",
        "m_Labels.Font.Color",
        "m_Labels.Font.Flags",
        "m_Labels.Font.Height",
        "m_Labels.Font.Name",
        "m_Labels.iXTextSize",
        "m_Labels.iYTextSize",
        "m_Labels.LabelPosition",
        "m_List.m_iImageHeight",
        "m_List.m_iImageOffset",
        "m_nIsotropicType",
        "m_nShowFrameType",
        "m_Positioning.iLabelHeight",
        "m_Positioning.iNeedleMovement",
        "m_Positioning.iOffset",
        "m_Positioning.iScaleLength",
        "m_Positioning.iScaleMovement",
        "m_Positioning.iUnitHeight",
        "m_PositioningValues.PositioningSource",
        "m_Scale.b3Deffect",
        "m_Scale.dwColor",
        "m_Scale.iLineWidth",
        "m_Scale.iScaleProportion",
        "m_Scale.rMainScale",
        "m_Scale.rScaleEnd",
        "m_Scale.rScaleStart",
        "m_Scale.rSubScale",
        "m_Scale.ScaleType",
        "m_Scale.ShowScale",
        "m_Scale.SubScalePosition",
        "m_SelectionConfiguration.bHighlightCells",
        "m_SelectionConfiguration.dwSelectionColor",
        "m_SelectionConfiguration.pSelYVariable",
        "m_SelectionConfiguration.SelectionType",
        "m_StaticCenter.iX",
        "m_StaticCenter.iY",
        "m_StaticColors.dwAlarmColor",
        "m_StaticColors.dwFillColor",
        "m_StaticColors.dwFrameColor",
        "m_StaticColors.dwNormalColor",
        "m_StaticElementLook.dwFillFlags",
        "m_StaticElementLook.dwFrameFlags",
        "m_StaticElementLook.iLineWidth",
        "m_StaticPosition",
        "m_StaticPosition.iHeight",
        "m_StaticPosition.iWidth",
        "m_StaticPosition.iX",
        "m_StaticPosition.iY",
        "m_StaticPosition.m_iAngle",
        "m_StaticTexts.pstText",
        "m_StaticTexts.pstToolTip",
        "m_StaticType",
        "m_stBitmapID",
        "m_stStaticID",
        "m_SubRange.bSubRange",
        "m_SubRange.iEndIndex",
        "m_TextProperties.TextPropSource",
        "m_xUseNewLook",
        "pVariable",
        "RowHeaderWidth",
        "ScrollbarSize",
        "ShowColumnHeader",
        "ShowRowHeader",
    ];

    // Friendly names for the properties an agent edits most.
    private static readonly (string Alias, string Path)[] Aliases =
    [
        ("Text", "m_StaticTexts.pstText"),
        ("Tooltip", "m_StaticTexts.pstToolTip"),
        ("TextId", "_pstTextId"),
        ("TooltipId", "_pstTooltipId"),
        ("X", "m_StaticPosition.iX"),
        ("Y", "m_StaticPosition.iY"),
        ("Width", "m_StaticPosition.iWidth"),
        ("Height", "m_StaticPosition.iHeight"),
        ("Angle", "m_StaticPosition.m_iAngle"),
        ("CenterX", "m_StaticCenter.iX"),
        ("CenterY", "m_StaticCenter.iY"),
        ("Variable", "pVariable"),
        ("Image", "m_stStaticID"),
        ("ImageOn", "m_BitmapInfo.m_stStaticIDON"),
        ("ImageOff", "m_BitmapInfo.m_stStaticIDOFF"),
        ("BackgroundImage", "m_Background.m_stBitmapID"),
        ("ShowFrame", "m_bShowFrame"),
        ("LineWidth", "m_StaticElementLook.iLineWidth"),
        ("FrameColor", "m_StaticColors.dwFrameColor"),
        ("FillColor", "m_StaticColors.dwFillColor"),
        ("NormalColor", "m_StaticColors.dwNormalColor"),
        ("AlarmColor", "m_StaticColors.dwAlarmColor"),
        ("ButtonMode", "m_ElemType"),
        ("ShapeType", "m_StaticType"),
    ];

    private static readonly Dictionary<uint, string> ById = Paths.ToDictionary(Crc32, p => p);
    private static readonly Dictionary<string, string> PathByAlias = Aliases.ToDictionary(a => a.Alias, a => a.Path, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> AliasByPath = Aliases.ToDictionary(a => a.Path, a => a.Alias, StringComparer.Ordinal);

    public static string? NameOf(uint id) => ById.GetValueOrDefault(id);

    public static string? AliasOf(string path) => AliasByPath.GetValueOrDefault(path);

    /// <summary>A member path for an alias or a path (known or not); null for neither.</summary>
    public static string? Resolve(string aliasOrPath)
        => PathByAlias.TryGetValue(aliasOrPath, out var path) ? path : aliasOrPath.Length > 0 ? aliasOrPath : null;

    public static uint IdOf(string path) => Crc32(path);

    public static IReadOnlyCollection<string> AliasNames => PathByAlias.Keys;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static uint Crc32(string text)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(text))
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}