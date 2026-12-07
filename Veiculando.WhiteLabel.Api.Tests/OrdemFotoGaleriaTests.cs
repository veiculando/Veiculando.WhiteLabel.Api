using System;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.OrdensServico;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    /// <summary>
    /// VEI-SUP-32: a foto da galeria da Exibidora concluía a OS sem gravar arquivo nem
    /// CheckingFoto. Agora é uma foto por peça, gravada como checking da peça, e a OS
    /// só conclui quando todas as peças têm foto.
    /// </summary>
    [Collection(DatabaseCollection.Nome)]
    public class OrdemFotoGaleriaTests
    {
        private const int Afiliada = 9366;
        private readonly SqlServerFixture _db;

        public OrdemFotoGaleriaTests(SqlServerFixture db) => _db = db;

        private async Task<(WlApiFactory Factory, HttpClient Client, int Ordem, int Peca1, int Peca2)> Preparar(string sufixo, bool piNaPeca2 = true)
        {
            await Seed.AfiliadaAsync(Afiliada);
            var email = $"galeria-{sufixo}@exemplo.com";
            await Seed.OperadorAsync(Afiliada, email, new[] { "PecaGerenciar", "CheckingGerenciar" });
            await Seed.ServicoCoreAsync(Afiliada);
            var peca1 = await Seed.PecaAsync(await Seed.LocalAsync(Afiliada, "LG1" + sufixo), "PG1" + sufixo);
            var peca2 = await Seed.PecaAsync(await Seed.LocalAsync(Afiliada, "LG2" + sufixo), "PG2" + sufixo);
            await PiNoPeriodo(peca1, "GA1" + sufixo);
            if (piNaPeca2) await PiNoPeriodo(peca2, "GA2" + sufixo);

            int id;
            using (var ctx = new VeiculandoDataContext())
            {
                var pecas = await ctx.Pecas.Include(p => p.Local.Cidade).Where(p => p.Id == peca1 || p.Id == peca2).ToListAsync();
                var ordem = new OrdemServico(await ctx.Afiliadas.FindAsync(Afiliada), await ctx.Periodos.FindAsync(1),
                    5000 + await ctx.OrdensServico.CountAsync(o => o.IdAfiliada == Afiliada),
                    pecas.Select(p => p.Local.Cidade).Distinct().ToArray(), pecas.ToArray(), await ctx.Usuarios.FindAsync(1));
                ctx.OrdensServico.Add(ordem);
                await ctx.SaveChangesAsync();
                id = ordem.Id;
                // Baixa manual da colagem já dada: sem colador nem fiscal, aguardando foto.
                await ctx.Database.ExecuteSqlCommandAsync("UPDATE OrdemServico SET Status=@p0 WHERE Id=@p1",
                    (int)StatusOrdemServicoEnum.AguardandoFoto, id);
            }

            var factory = new WlApiFactory(_db, Afiliada);
            return (factory, await factory.ClienteAutenticadoAsync(email, Seed.SenhaPadrao), id, peca1, peca2);
        }

        // PI da afiliada no período 1 (o da OS), ligado à peça por PecaPeriodoStatus.
        private static async Task PiNoPeriodo(int pecaId, string codigo)
        {
            var piId = await Seed.InsercaoAsync(Afiliada, codigo, pecaId);
            using var ctx = new VeiculandoDataContext();
            await ctx.Database.ExecuteSqlCommandAsync(@"UPDATE PedidoItem SET IdPeriodo=1
                WHERE Id IN (SELECT IdPedidoItem FROM PedidoInsercaoItem WHERE IdPedidoInsercao=@p0);
                INSERT PecaPeriodoStatus (IdPeca, IdPeriodo, Status, IdPedidoInsercao) VALUES (@p1, 1, 0, @p0);",
                piId, pecaId);
        }

        private static MultipartFormDataContent Foto()
        {
            var form = new MultipartFormDataContent();
            var bytes = new ByteArrayContent(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jX1sAAAAASUVORK5CYII="));
            bytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(bytes, "foto", "foto.png");
            return form;
        }

        private static async Task<string> Status(HttpResponseMessage resposta) =>
            (await resposta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString();

        private static async Task<int> FotosDaPeca(int pecaId)
        {
            using var ctx = new VeiculandoDataContext();
            return await ctx.CheckingFotos.CountAsync(f => f.CheckingItem.IdPeca == pecaId);
        }

        [Fact]
        public async Task Cada_foto_grava_o_checking_da_peca_e_a_OS_so_conclui_com_todas()
        {
            var (factory, client, ordem, peca1, peca2) = await Preparar("ok");
            using var _ = factory;

            var primeira = await client.PostAsync($"/api/wl/ordens-servico/{ordem}/pecas/{peca1}/foto-galeria", Foto());
            primeira.StatusCode.Should().Be(HttpStatusCode.OK, await primeira.Content.ReadAsStringAsync());
            (await Status(primeira)).Should().Be("FotoEmAndamento");
            (await FotosDaPeca(peca1)).Should().Be(1);

            var repetida = await client.PostAsync($"/api/wl/ordens-servico/{ordem}/pecas/{peca1}/foto-galeria", Foto());
            repetida.StatusCode.Should().Be(HttpStatusCode.Conflict);

            var segunda = await client.PostAsync($"/api/wl/ordens-servico/{ordem}/pecas/{peca2}/foto-galeria", Foto());
            segunda.StatusCode.Should().Be(HttpStatusCode.OK, await segunda.Content.ReadAsStringAsync());
            (await Status(segunda)).Should().Be("Concluida");
            (await FotosDaPeca(peca2)).Should().Be(1);
            factory.Uploads.Files.Should().HaveCount(2);
        }

        [Fact]
        public async Task Peca_sem_PI_no_periodo_e_recusada_sem_gravar_nem_mudar_a_OS()
        {
            var (factory, client, ordem, _, peca2) = await Preparar("sp", piNaPeca2: false);
            using var __ = factory;

            var resposta = await client.PostAsync($"/api/wl/ordens-servico/{ordem}/pecas/{peca2}/foto-galeria", Foto());

            resposta.StatusCode.Should().Be(HttpStatusCode.Conflict);
            factory.Uploads.Files.Should().BeEmpty();
            using var ctx = new VeiculandoDataContext();
            (await ctx.OrdensServico.SingleAsync(o => o.Id == ordem)).Status.Should().Be(StatusOrdemServicoEnum.AguardandoFoto);
        }
    }
}
