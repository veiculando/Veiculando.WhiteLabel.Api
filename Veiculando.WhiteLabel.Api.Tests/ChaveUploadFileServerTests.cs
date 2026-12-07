using System.Net.Http;
using FluentAssertions;
using Veiculando.WhiteLabel.Api.Services;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    // VEI-SUP-25
    public class ChaveUploadFileServerTests
    {
        [Fact]
        public void Chave_configurada_vai_no_cabecalho()
        {
            using var client = new HttpClient();
            ChaveUploadFileServer.Aplicar(client, "segredo");
            client.DefaultRequestHeaders.GetValues(ChaveUploadFileServer.Cabecalho).Should().Equal("segredo");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Sem_chave_nao_manda_cabecalho(string chave)
        {
            using var client = new HttpClient();
            ChaveUploadFileServer.Aplicar(client, chave);
            client.DefaultRequestHeaders.Contains(ChaveUploadFileServer.Cabecalho).Should().BeFalse();
        }
    }
}
