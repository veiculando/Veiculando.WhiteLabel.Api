using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    /// <summary>
    /// VEI-RD-35a: tipos de suporte e formatos em uso pelas peças da exibidora, só leitura.
    /// </summary>
    [Collection(DatabaseCollection.Nome)]
    public class FormatosTests
    {
        private const int Afiliada = 9381;
        private const int OutraAfiliada = 9382;
        private readonly SqlServerFixture _db;

        public FormatosTests(SqlServerFixture db) => _db = db;

        private static async Task<int> FormatoAsync(int midia, decimal largura, decimal altura, short resL, short resA, string extensoes)
        {
            using var ctx = new VeiculandoDataContext();
            return await ctx.Database.SqlQuery<int>($@"
INSERT INTO Formato (MidiaTipo, Largura, Altura, ResolucaoLargura, ResolucaoAltura, Duracao, ExtensoesAceitas, DataCadastro, DataAtualizacao, StatusExibicao)
VALUES ({midia}, {largura.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {altura.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {resL}, {resA}, 10, '{extensoes}', GETDATE(), GETDATE(), 1);
SELECT CAST(SCOPE_IDENTITY() AS INT);").SingleAsync();
        }

        private static async Task UsarFormatoAsync(int pecaId, int formatoId)
        {
            using var ctx = new VeiculandoDataContext();
            await ctx.Database.ExecuteSqlCommandAsync($"UPDATE Peca SET IdFormatoArteFinal = {formatoId} WHERE Id = {pecaId}");
        }

        [Fact]
        public async Task Lista_so_tipos_e_formatos_em_uso_pela_afiliada_e_recusa_escrita()
        {
            const string email = "formatos9381@teste.local";
            await Seed.OperadorAsync(Afiliada, email, new[] { "PecaGerenciar" });
            var local = await Seed.LocalAsync(Afiliada, "LF9381");
            var p1 = await Seed.PecaAsync(local, "PF9381A");
            var p2 = await Seed.PecaAsync(local, "PF9381B");
            await Seed.PecaAsync(local, "PF9381C"); // sem formato: conta como peça, não como formato
            var fisico = await FormatoAsync(1, 9m, 3m, 0, 0, "pdf,jpg");
            await UsarFormatoAsync(p1, fisico);
            await UsarFormatoAsync(p2, fisico);

            // Formato usado só por outra afiliada não aparece.
            var outroLocal = await Seed.LocalAsync(OutraAfiliada, "LF9382");
            var outraPeca = await Seed.PecaAsync(outroLocal, "PF9382A");
            var alheio = await FormatoAsync(1, 12m, 4m, 0, 0, "pdf");
            await UsarFormatoAsync(outraPeca, alheio);

            using var factory = new WlApiFactory(_db, Afiliada);
            using var client = await factory.ClienteAutenticadoAsync(email, Seed.SenhaPadrao);

            var tipos = await client.GetFromJsonAsync<JsonElement[]>("/api/wl/tipos-suporte");
            tipos.Should().ContainSingle();
            tipos![0].GetProperty("pecas").GetInt32().Should().Be(3);
            tipos[0].GetProperty("formatos").GetInt32().Should().Be(1);

            var formatos = await client.GetFromJsonAsync<JsonElement[]>("/api/wl/formatos?tipoSuporteId=1");
            formatos.Should().ContainSingle();
            var f = formatos![0];
            f.GetProperty("id").GetInt32().Should().Be(fisico);
            f.GetProperty("pecas").GetInt32().Should().Be(2);
            f.GetProperty("resolucao").GetString().Should().Be("--");
            f.GetProperty("extensoesAceitas").EnumerateArray().Select(e => e.GetString()).Should().NotBeEmpty();
            f.GetProperty("nome").GetString().Should().NotBeNullOrWhiteSpace();

            (await client.GetFromJsonAsync<JsonElement[]>("/api/wl/formatos?tipoSuporteId=999")).Should().BeEmpty();

            foreach (var metodo in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            {
                (await client.SendAsync(new HttpRequestMessage(metodo, "/api/wl/formatos") { Content = JsonContent.Create(new { }) }))
                    .StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
                (await client.SendAsync(new HttpRequestMessage(metodo, "/api/wl/tipos-suporte") { Content = JsonContent.Create(new { }) }))
                    .StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
            }
        }
    }
}
