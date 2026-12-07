using System.Net.Http;

namespace Veiculando.WhiteLabel.Api.Services
{
    /// <summary>
    /// Segredo exigido pelo FileServer nas rotas de upload (VEI-SUP-25). O nome do
    /// cabeçalho é o de <c>UploadSeguro.Cabecalho</c> do Core.
    /// </summary>
    public static class ChaveUploadFileServer
    {
        public const string Cabecalho = "X-Upload-Key";

        public static void Aplicar(HttpClient client, string chave)
        {
            if (!string.IsNullOrWhiteSpace(chave))
                client.DefaultRequestHeaders.Add(Cabecalho, chave);
        }
    }
}
