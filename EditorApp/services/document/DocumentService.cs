using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EditorApp.source;
namespace EditorApp.services.document
{
    internal class DocumentService : IDocumentService
    {
        private readonly DocumentListExtractService _extractService;
        private readonly DocumentListDiffService _diffService;
        private readonly DocumentWriterService _writerService;
        public DocumentService()
        {
            _extractService = new DocumentListExtractService();
            _diffService = new DocumentListDiffService();
            _writerService = new DocumentWriterService(_diffService);
        }
        public async Task<string> ExtractBibliographyAsync(string filePath)
        {
            var result = await _extractService.ExtractBibliography(filePath);
            return result.Text;
        }

        public async Task<string> SaveAsProcessedAsync(string originalPath, IReadOnlyList<BibliographyItemResult> bibliography, string flag, string suffix = "_Обработано")
        {
            if (!File.Exists(originalPath))
                throw new FileNotFoundException("Файл не найден", originalPath);

            string directory = Path.GetDirectoryName(Path.GetFullPath(originalPath))!;
            string name = Path.GetFileNameWithoutExtension(originalPath);
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");

            if (flag == "list")
            {
                string listPath = Path.Combine(
                    directory, $"{name}_Список литературы_{timestamp}.docx");

                await Task.Run(() =>
                    _writerService.CreateBibliographyDocument(listPath, bibliography));

                return listPath;
            }

            string copyPath = Path.Combine(
                directory, $"{name}{suffix}_{timestamp}{Path.GetExtension(originalPath)}");

            await Task.Run(() => File.Copy(originalPath, copyPath, overwrite: false));
            return copyPath;
        }
        public Task OpenAsProcessed(string originalPath)
        {
            OpenWithDefaultApp(originalPath);
            return Task.CompletedTask;
        }
        
        private void OpenWithDefaultApp(string path)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(path) {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Не удалось открыть файл: {ex.Message}", ex);
            }
        }

    }
}
