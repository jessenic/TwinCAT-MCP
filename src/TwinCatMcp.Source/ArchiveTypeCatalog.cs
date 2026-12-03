namespace TwinCatMcp.Source;

/// <summary>
/// The archive types of graphical bodies (NWL and CFC) and the type GUID each one has in a body's &lt;TypeList&gt;.
/// Built from about 590 bodies written by TwinCAT 3.1 (4022 to 4026): every type name had exactly one GUID there.
/// The CFC jump and label and the SFC types come from bodies XAE stored in the probes (docs/GRAPHICAL_PROBES.md).
/// A body's TypeList is checked against this list; a name the list lacks is unknown, not wrong.
/// </summary>
public static class ArchiveTypeCatalog
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal)
    {
        // Primitive types.
        ["Boolean"] = "System.Boolean",
        ["Int32"] = "System.Int32",
        ["Int64"] = "System.Int64",
        ["String"] = "System.String",

        // FBD/LD (NWL).
        ["NWLImplementationObject"] = "{25e509de-33d4-4447-93f8-c9e4ea381c8b}",
        ["Network"] = "{d9a99d73-b633-47db-b876-a752acb25871}",
        ["BoxTreeAssign"] = "{9873c309-1f09-4ebf-9078-42d8057ef11b}",
        ["BoxTreeBox"] = "{acfc6f68-8e3a-4af5-bf81-3dd512095a46}",
        ["BoxTreeDemux"] = "{b1d55618-017c-4bc5-990a-55c2f27d9d3a}",
        ["BoxTreeOperand"] = "{9de7f100-1b87-424c-a62e-45b0cfc85ed2}",
        ["BoxTreeParallel"] = "{827b9ec2-2032-40da-9f4e-7670ca2d55a8}",
        ["BoxTreeTerminator"] = "{5f9848d3-568d-4cc5-9e31-8e28e9607ff1}",
        ["Flags"] = "{668066f2-6069-46b3-8962-8db8d13d7db2}",
        ["ILStatement"] = "{6a53a656-0ed2-439d-9798-f11da86e9f5e}",
        ["Operand"] = "{c9b2f165-48a2-4a45-8326-3952d8a3d708}",
        ["OperationMode"] = "{3b9474d0-c98b-4935-8ce5-65f06808350d}",
        ["Operator"] = "{bffb3c53-f105-4e85-aba2-e30df579d75f}",
        ["OutputItemList"] = "{f40d3e09-c02c-4522-a88c-dac23558cfc4}",
        ["ParamList"] = "{71496971-9e0c-4677-a832-b9583b571130}",
        ["STImplementationObject"] = "{3b83b776-fb25-43b8-99f2-3c507c9143fc}",
        ["STSnippet"] = "{b2131366-6917-4304-87a9-64c0585560a8}",
        ["TextDocument"] = "{f3878285-8e4f-490b-bb1b-9acbb7eb04db}",
        ["TextLine"] = "{a5de0b0b-1cb5-4913-ac21-9d70293ec00d}",
        ["POUImageProperty"] = "{bb741845-1ec5-4be9-bb0d-2cf7058af574}",

        // CFC.
        ["CFCImplementationObject"] = "{32d3375e-c010-41e2-9e43-b2fbf4f2b374}",
        ["CFCItemList"] = "{cd57ba20-558b-4b98-96c1-73c6000c3087}",
        ["CFCBoxElement"] = "{f5becf35-b1f3-4274-b411-81d4b63a1516}",
        ["CFCCommentElement"] = "{3487d131-7fd4-48ac-9e99-9e275c3b8ff8}",
        ["CFCConnection"] = "{5ae2e111-ecff-4a21-b647-2d4da63f8db7}",
        ["CFCInputElement"] = "{d51129f5-df27-4886-99d1-c564d2e2c1f6}",
        ["CFCInputPin"] = "{c994f6e0-311a-4a1c-bc38-75fe34892406}",
        ["CFCInputPinWithSetReset"] = "{5c3476a8-05c5-430e-861c-9cfa51d68ca8}",
        ["CFCJumpElement"] = "{404fa8fc-32e0-49d9-b784-1152d85ce7b3}",
        ["CFCLabelElement"] = "{0ed44292-0b2c-49ee-b8bf-907ddca2abd0}",
        ["CFCOutputElement"] = "{8d9e2b78-3efe-4fe4-8160-f3a7381ddd8f}",
        ["CFCOutputPin"] = "{65582d84-cf18-4ca0-be59-bf5a3d00b8f8}",
        ["CFCReturnElement"] = "{b3224749-f9d1-4135-a0db-010f406d1105}",
        ["CFCReturnText"] = "{fff1e223-4c07-403a-8f65-ee9035c0ad4d}",
        ["CFCRoutingPathTable"] = "{4b8bcc79-5980-4868-b49e-005a8148859b}",
        ["CFCText"] = "{72f2b13f-5349-4a8a-bbe6-2bccf3f42179}",
        ["KindOfCall"] = "{77f43dfe-ca6a-4869-828f-7609d8ed6ea6}",
        ["ProcessValueAccess"] = "{88453c7d-d652-4a27-a1b0-a1953be49a5c}",
        ["SetReset"] = "{24449d48-c96a-49c4-b9d1-a4ea34aedce3}",
        ["SetResetRef"] = "{233bc97c-69fe-4d29-b40e-a9a9b854044e}",
        // The TypeGuidAttribute of these classes in CFCObject.plugin.dll (the same in 4024.78 and 4026.27). A body that
        // uses them stayed bound, built and exported on both builds (docs/GRAPHICAL_PROBES.md, section 11).
        ["CFCComposerElement"] = "{a4751422-6e5b-4ae2-a4e0-8fff1adc15a8}",
        ["CFCSelectorElement"] = "{f7f87748-4e00-446f-a611-911d09ba7bcc}",
        ["CFCSourceConnectionMark"] = "{cfa51168-a508-4d4f-a62d-d65bd44a895b}",
        ["CFCSinkConnectionMark"] = "{9e94943e-4951-4da7-a4e2-1f1bb71a6228}",
        // The pin of a VAR_IN_OUT: XAE stored it with this GUID after a PLCopen import of a box with an in-out pin (both builds).
        ["CFCInOutPin"] = "{1570565e-4cd5-490e-9211-f9985790d5db}",

        // SFC, and the value types of SFC attributes. Captured from XAE 3.1.4024.78 and 3.1.4026.27 (the probe fixtures).
        ["SFCImplementationObject"] = "{74f81948-1328-492c-b6c1-a9ea72048b28}",
        ["SFCSegment"] = "{f1db7f6f-4774-46a6-ad9b-a94414f875fc}",
        ["SFCElementList"] = "{587d6556-cfe6-4e76-9cc9-fc0daf0c8c29}",
        ["SFCStep"] = "{86ee92a2-d863-4136-be27-82b36d84211c}",
        ["SFCTransition"] = "{4ecb29e8-a90a-4646-84ac-2ff54215ab29}",
        ["SFCBranch"] = "{e221b778-bb8f-44ba-8a6a-f796287d4e62}",
        ["SFCJump"] = "{7e39ac27-154f-419a-a255-6a6cf37d5ed0}",
        ["SFCActionAssociation"] = "{a94bb75d-5fb3-40ad-9d01-41d5b980784d}",
        ["SFCAttribute"] = "{21f3f16e-04fa-4637-b6b7-d84e4192e99f}",
        ["SFCAttributeCategory"] = "{679adacf-f2a4-4167-a3f7-d21cfc5d451f}",
        ["SFCAttributeDescription"] = "{d851789d-af2c-4990-9d48-a7bdc9181773}",
        ["StringValue"] = "{778c8bac-3fa0-41e1-99d3-2b628d12d3e5}",
        ["BoolValue"] = "{89e1c7bb-c9f8-4be3-b8a7-019cdbb9f7e8}",
        ["EnumValue"] = "{4dd7572b-4b9d-4d35-963e-6a34a4aaa5c1}",
        ["EnumEntry"] = "{4185e6da-1717-44c9-b705-102861764479}",
        ["EnumValueTemplate"] = "{d6bfe4f0-d62f-4b5f-9f95-2bbeb1950e28}",
        ["ArrayList"] = "System.Collections.ArrayList",
        ["Guid"] = "System.Guid",
    };

    /// <summary>Every type name in the catalog.</summary>
    public static IReadOnlyCollection<string> Names => Types.Keys;

    /// <summary>The GUID (or .NET type name for a primitive) TwinCAT writes for <paramref name="typeName"/>.</summary>
    public static bool TryGetGuid(string typeName, out string guid) => Types.TryGetValue(typeName, out guid!);

    /// <summary>
    /// Entries of a TypeList that do not agree with the catalog: a GUID that differs from the catalog's, or a name
    /// the catalog does not have. Empty when every entry is known and correct.
    /// </summary>
    public static IReadOnlyList<string> Check(IEnumerable<KeyValuePair<string, string>> typeList)
    {
        var issues = new List<string>();
        foreach (var (name, guid) in typeList)
        {
            if (!Types.TryGetValue(name, out var expected))
                issues.Add($"Type '{name}' is not in the type catalog.");
            else if (!string.Equals(expected, guid.Trim(), StringComparison.OrdinalIgnoreCase))
                issues.Add($"Type '{name}' has GUID {guid.Trim()}; TwinCAT writes {expected}.");
        }
        return issues;
    }
}
