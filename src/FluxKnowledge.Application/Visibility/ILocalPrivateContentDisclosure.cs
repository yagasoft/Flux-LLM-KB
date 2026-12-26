namespace FluxKnowledge.Application.Visibility;

/// <summary>Applies the retained-content secret boundary before trusted-local disclosure.</summary>
public interface ILocalPrivateContentDisclosure
{
    LocalDisclosureResult Evaluate(string value, LocalDisclosureKind kind);

    // Permission to select extracts only. Neither the input nor the resulting note is approved for disclosure.
    bool CanSummariseCodexReply(string value) => false;

    LocalDisclosureResult EvaluateDecodedText(string value) => Evaluate(value, LocalDisclosureKind.CodeExcerpt);

    LocalDisclosureResult EvaluateCode(string value, LocalDisclosureKind kind,
        CodeDisclosureWindow? proof, int headerLength = 0) => Evaluate(value, kind);

    LocalDisclosureResult EvaluateCodeGuard(string value, LocalDisclosureKind kind,
        CodeDisclosureWindow? proof, int disclosedStart, int disclosedLength) => EvaluateCode(value, kind, proof);
}
