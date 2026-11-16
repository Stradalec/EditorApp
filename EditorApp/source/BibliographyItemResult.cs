using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace EditorApp.source
{
    public enum BibliographyItemStatus
    {
        Formatted,
        Failed,
        MissingData
    }

    public sealed record BibliographyItemResult(
        string OriginalText,
        string OutputText,
        BibliographyItemStatus Status);
}
