using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using EditorApp.source;
using DocumentFormat.OpenXml;

namespace EditorApp.services.document
{
    internal class DocumentWriterService
    {
        private readonly DocumentListDiffService _diffService;
        public DocumentWriterService(DocumentListDiffService diffService)
        {
            _diffService = diffService;
        }
        public void CreateBibliographyDocument(
            string outputPath,
            IReadOnlyList<BibliographyItemResult> bibliography)
        {
            using var document = WordprocessingDocument.Create(
                outputPath, WordprocessingDocumentType.Document);

            var mainPart = document.AddMainDocumentPart();
            var body = new Body();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);

            body.AppendChild(new Paragraph(
                new Run(
                    new RunProperties(new Bold()),
                    new Text("Список литературы"))));

            var sample = new Paragraph();

            foreach (var item in bibliography)
            {
                var paragraph = _diffService.CreateDiffParagraph(
                    item.OutputText, item.OriginalText, sample);

                string? color = item.Status switch {
                    BibliographyItemStatus.Failed => "B45309",
                    BibliographyItemStatus.MissingData => "7E22CE",
                    _ => null
                };

                if (color != null)
                {
                    foreach (var run in paragraph.Descendants<Run>())
                    {
                        run.RunProperties ??= new RunProperties();
                        run.RunProperties.Color = new Color { Val = color };
                    }
                }

                body.AppendChild(paragraph);
            }

            mainPart.Document.Save();
        }
        private Paragraph GetFirstBibliographyParagraph(WordprocessingDocument inputDocument)
        {
            var body = inputDocument.MainDocumentPart.Document.Body;
            bool foundStart = false;

            foreach (var element in body.Elements())
            {
                if (element is Paragraph paragraph)
                {
                    string text = paragraph.InnerText;
                    string[] keywords = { "Список литературы", "Библиографический список", "Список источников", "Список использованных источников", "список использованной литературы" };
                    bool containsList = keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
                    if (!foundStart && containsList)
                    {
                        foundStart = true;
                        continue;
                    }

                    if (foundStart && !string.IsNullOrWhiteSpace(text))
                    {
                        return paragraph;
                    }
                }
            }

            return null;
        }
        
    }
}
