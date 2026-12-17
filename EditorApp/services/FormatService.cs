using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.ExtendedProperties;
using DocumentFormat.OpenXml.Packaging;

using DocumentFormat.OpenXml.Vml;
using DocumentFormat.OpenXml.Wordprocessing;
using EditorApp.source;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace EditorApp.services
{
    internal class FormatService : IFormatService
    {
        private readonly HttpClient _httpClient;
        private readonly HttpClient _linkHttpClient;
        public FormatService(HttpClient httpClient, HttpClient linkHttpClient)
        {
            _httpClient = httpClient;
            _linkHttpClient = linkHttpClient;
        }

        public async Task<IReadOnlyList<BibliographyItemResult>> FormatBibliographyAsync(
            string rawText,
            TemplateItem selectedTemplate,
            IProgress<(int current, int total)> progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(rawText))
                return Array.Empty<BibliographyItemResult>();

            var items = SplitIntoBibliographyItems(rawText);
            var results = new List<BibliographyItemResult>(items.Count);

            foreach (string item in items)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    results.Add(await FormatSingleItemAsync(
                        item, selectedTemplate, cancellationToken));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                progress?.Report((results.Count, items.Count));
            }

            return results;
        }

        private async Task<BibliographyItemResult> FormatSingleItemAsync(
            string item,
            TemplateItem selectedTemplate,
            CancellationToken cancellationToken)
        {
            var fallback = new BibliographyItemResult(item, item, BibliographyItemStatus.Failed);

            try
            {
                var request = new ListRequest {
                    text = item,
                    language = DetectLanguage(item),
                    templateId = selectedTemplate?.Id ?? "default"
                };

                using var response = await _httpClient.PostAsJsonAsync(
                    "format", request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                    return fallback;

                var data = await response.Content.ReadFromJsonAsync<ListResponse>(
                    cancellationToken: cancellationToken);

                if (data == null)
                    return fallback;

                const string sectionMarker = "[Элемент: sectPr]";
                string output = data.result?.Trim() ?? string.Empty;

                if (output.EndsWith(sectionMarker, StringComparison.OrdinalIgnoreCase))
                    output = output.Substring(0, output.Length - sectionMarker.Length);

                output = RemoveExtraSpaces(output);

                if (data.missing_data)
                {
                    return new BibliographyItemResult(
                        item,
                        string.IsNullOrWhiteSpace(output) ? item : output,
                        BibliographyItemStatus.MissingData);
                }

                return string.IsNullOrWhiteSpace(output)
                    ? fallback
                    : new BibliographyItemResult(item, output, BibliographyItemStatus.Formatted);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return fallback;
            }
            catch (HttpRequestException)
            {
                return fallback;
            }
            catch (System.Text.Json.JsonException)
            {
                return fallback;
            }
        }
        private List<string> SplitIntoBibliographyItems(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return new List<string>();
            }
            var lines = text.Split(new[] { "\result\n", "\result", "\n" }, StringSplitOptions.None);

            var items = new List<string>();
            foreach (var line in lines)
            {
                var trimmed = line.Trim();

                if (!HasVisibleText(trimmed))
                    continue;

                if (trimmed.StartsWith("[Элемент:", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Regex.IsMatch(trimmed, @"^\d{1,3}[\.\)\-\–\—]\s*$"))
                    continue;

                items.Add(trimmed);
            }

            return items;
        }

        private static bool HasVisibleText(string text)
        {
            return text.Any(ch =>
                !char.IsWhiteSpace(ch) &&
                !char.IsControl(ch) &&
                char.GetUnicodeCategory(ch) !=
                    System.Globalization.UnicodeCategory.Format);
        }
        
        private string RemoveExtraSpaces(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return text;

            text = Regex.Replace(text, @"\s{2,}", " ");

            return text.Trim();
        }
        public async Task<List<(string text, string url, bool isAlive)>> CheckLinksAsync(string filePath, IProgress<(int current, int total)>? progress, CancellationToken token)
        {
            var collected = new List<(string text,string url,OpenXmlElement? element, List<Run>? plainRuns)>();
            var result = new List<(string text, string url, bool isAlive)>();
            WordprocessingDocument document = WordprocessingDocument.Open(filePath, true);
            var mainDocumentPart = document.MainDocumentPart;
            if (mainDocumentPart?.Document?.Body == null)
            {
                return result;
            }
            var links = mainDocumentPart.Document.Body.Descendants<Hyperlink>();
            foreach (var link in links) 
            {
                if (link.Id == null)
                {
                    continue;
                }
                var relationship = mainDocumentPart.HyperlinkRelationships.FirstOrDefault(relation => relation.Id == link.Id);
                if (relationship == null)
                {
                    continue;
                }
                string url = relationship.Uri.ToString();
                var text = string.Concat(link.Descendants<Text>().Select(linkText => linkText.Text));
                collected.Add((text, url, link, null));
            }
            foreach (var fieldSimple in mainDocumentPart.Document.Body.Descendants<OpenXmlElement>().Where(element => element.LocalName == "fldSimple"))
            {
                var instruct = fieldSimple.GetAttributes().FirstOrDefault(attribute => attribute.LocalName == "instr").Value;
                var url = ExtractUrlFromHyperlinkInstruction(instruct);
                if (url == null) continue;

                var text = string.Concat(fieldSimple.Descendants<Text>().Select(text => text.Text));
                if (string.IsNullOrWhiteSpace(text)) text = url;
                collected.Add((text, url, fieldSimple, null));
            }
            string? currentInstr = null;
            bool inField = false;

            foreach (var element in mainDocumentPart.Document.Body.Descendants<OpenXmlElement>())
            {
                if (element.LocalName == "fldChar")
                {
                    var fldType = element.GetAttributes().FirstOrDefault(attribute => attribute.LocalName == "fldCharType").Value;

                    if (string.Equals(fldType, "begin", StringComparison.OrdinalIgnoreCase))
                    {
                        inField = true;
                        currentInstr = "";
                    }
                    else if (string.Equals(fldType, "end", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(currentInstr))
                        {
                            var url = ExtractUrlFromHyperlinkInstruction(currentInstr);
                            if (url != null && !collected.Any(result => result.Item2.Equals(url, StringComparison.OrdinalIgnoreCase)))
                            {
                                break;
                            }
                                
                        }

                        inField = false;
                        currentInstr = null;
                    }

                    continue;
                }

                if (inField && element.LocalName == "instrText")
                {
                    currentInstr += element.InnerText;
                }
            }
            CollectPlainTextLinks(mainDocumentPart.Document.Body, collected);
            var checkedUrls = new Dictionary<string, bool>(StringComparer.Ordinal);
            result = new List<(string text, string url, bool isAlive)>(collected.Count);

            int total = collected.Count;
            for (int tryUrlIndex = 0; tryUrlIndex < total; ++tryUrlIndex)
            {
                token.ThrowIfCancellationRequested();

                var (text, url, element, plainRuns) = collected[tryUrlIndex];

                if (!checkedUrls.TryGetValue(url, out bool ok))
                {
                    ok = await TryUrlAsync(url, token);
                    checkedUrls.Add(url, ok);
                }

                if (plainRuns != null)
                {
                    if (ok)
                    {
                        var target = mainDocumentPart.AddHyperlinkRelationship(
                            new Uri(url, UriKind.Absolute), isExternal: true);

                        var hyperlink = new Hyperlink { Id = target.Id };
                        plainRuns[0].InsertBeforeSelf(hyperlink);

                        foreach (var run in plainRuns)
                        {
                            run.RunProperties ??= new RunProperties();
                            run.RunProperties.Color = new Color { Val = "0563C1" };
                            run.RunProperties.Underline = new Underline {
                                Val = UnderlineValues.Single
                            };
                            run.Remove();
                            hyperlink.AppendChild(run);
                        }
                    }
                    else
                    {
                        foreach (var run in plainRuns)
                        {
                            run.RunProperties ??= new RunProperties();
                            run.RunProperties.Color = new Color { Val = "FF0000" };
                        }
                    }
                }
                else if (!ok && element != null)
                {
                    PaintLinkRed(element);
                }

                result.Add((text, url, ok));

                progress?.Report((tryUrlIndex + 1, total));
            }
            mainDocumentPart.Document.Save();
            document.Dispose();
            return result;
        }
        private static void CollectPlainTextLinks(Body body, List<(string text, string url, OpenXmlElement? element, List<Run>? plainRuns)> collected)
        {
            foreach (var paragraph in body.Descendants<Paragraph>())
            {
                if (paragraph.Descendants<FieldChar>().Any())
                    continue;

                var runs = new List<Run>();

                foreach (var child in paragraph.ChildElements.ToList())
                {
                    if (child is Run run &&
                        run.Elements<Text>().Any() &&
                        run.ChildElements.All(part => part is Text || part is RunProperties))
                    {
                        runs.Add(run);
                        continue;
                    }

                    CollectLinksFromTextRuns(runs, collected);
                    runs.Clear();
                }

                CollectLinksFromTextRuns(runs, collected);
            }
        }

        private static void CollectLinksFromTextRuns(
            List<Run> runs,
            List<(string text, string url, OpenXmlElement? element, List<Run>? plainRuns)> collected)
        {
            if (runs.Count == 0)
                return;

            const string pattern =
                @"https?://[^\s<>""«»]+?(?=(?<date>\(дата[ \t]+обращения[ \t]*:)|[\s<>""«»]|$)";

            var pieces = runs.Select(run =>
                (Run: run, Text: string.Concat(run.Elements<Text>().Select(node => node.Text))))
                .Where(piece => piece.Text.Length > 0)
                .ToArray();

            string text = string.Concat(pieces.Select(piece => piece.Text));
            var matches = Regex.Matches(
                text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            int position = 0;
            int pieceIndex = 0;
            int offset = 0;

            
            void CopyUntil(int end, List<Run>? linkRuns = null)
            {
                while (position < end)
                {
                    var piece = pieces[pieceIndex];
                    int count = Math.Min(end - position, piece.Text.Length - offset);

                    var copy = (Run)piece.Run.CloneNode(false);
                    if (piece.Run.RunProperties != null)
                        copy.RunProperties = (RunProperties)piece.Run.RunProperties.CloneNode(true);

                    copy.AppendChild(new Text(piece.Text.Substring(offset, count)) {
                        Space = SpaceProcessingModeValues.Preserve
                    });

                    runs[0].InsertBeforeSelf(copy);
                    linkRuns?.Add(copy);

                    position += count;
                    offset += count;

                    if (offset == piece.Text.Length)
                    {
                        pieceIndex++;
                        offset = 0;
                    }
                }
            }

            foreach (Match match in matches)
            {
                string url = match.Value;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    string.IsNullOrEmpty(uri.Host))
                {
                    continue;
                }

                CopyUntil(match.Index);

                var linkRuns = new List<Run>();
                CopyUntil(match.Index + match.Length, linkRuns);
                collected.Add((url, url, null, linkRuns));

                if (match.Groups["date"].Success)
                {
                    runs[0].InsertBeforeSelf(new Run(new Text(" ") {
                        Space = SpaceProcessingModeValues.Preserve
                    }));
                }
            }

            if (position == 0)
                return;

            CopyUntil(text.Length);

            foreach (var run in runs)
                run.Remove();
        }
        private static string? ExtractUrlFromHyperlinkInstruction(string? instr)
        {
            if (string.IsNullOrWhiteSpace(instr)) 
            {
                return null;
            } 
            var match = Regex.Match(instr, @"HYPERLINK\s+""(?<url>[^""]+)""", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["url"].Value : null;
        }
        public async Task<bool> TryUrlAsync(string url, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await _linkHttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token);

                return response.IsSuccessStatusCode;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return false;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }

        private static void PaintLinkRed(OpenXmlElement element)
        {
            var runs = element.Descendants<Run>();

            foreach (var run in runs)
            {
                run.RunProperties ??= new RunProperties();
                run.RunProperties.Color = new Color() { Val = "FF0000" };
            }
        }


        internal static string DetectLanguage(string inputString)
        {
            if (string.IsNullOrWhiteSpace(inputString))
            {
                return "RU";
            }


            bool hasHttpsLink = inputString.Contains("https://", StringComparison.OrdinalIgnoreCase);
            bool hasRussianLetter = Regex.IsMatch(inputString, @"[А-Яа-яЁё]");

            if (hasHttpsLink && hasRussianLetter)
            {
                return "RU";
            }
                

            int ruCount = Regex.Matches(inputString, @"[А-Яа-яЁё]").Count;
            int enCount = Regex.Matches(inputString, @"[A-Za-z]").Count;

            return ruCount > enCount ? "RU" : "EN";
        }
    }
}

