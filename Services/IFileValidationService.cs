using Veiculando.Shared.Uploads;
using Microsoft.AspNetCore.Http;

namespace Veiculando.WhiteLabel.Api.Services
{
    public interface IFileValidationService
    {
        bool IsValidFile(IFormFile file, long maxSizeBytes, out string errorMessage);
        /// <summary>VEI-RD-156b: tamanho e formato pela PoliticaUpload; extensao vem do conteúdo, sem ponto.</summary>
        bool Validar(IFormFile file, RegraUpload regra, out string extensao, out string erro);
        string SanitizeFileName(string originalFileName);
    }
}
