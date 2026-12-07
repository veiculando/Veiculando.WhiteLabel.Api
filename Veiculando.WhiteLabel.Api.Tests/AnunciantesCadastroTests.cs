using System;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.WhiteLabel.Api.Services;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    /// <summary>
    /// VEI-SUP-68: o POST /api/wl/anunciantes gerava o código do Cliente com os dígitos
    /// do CNPJ (o Core exige letra no início) e repassava telefone nulo (500 no Core);
    /// a venda direta não achava a agência quando o CNPJ estava gravado com máscara.
    /// </summary>
    [Collection(DatabaseCollection.Nome)]
    public class AnunciantesCadastroTests
    {
        private const int Tenant = 9364;
        /// <summary>Id fixo e alto: com IDENTITY, a linha poderia ocupar um Id que o Seed reserva.</summary>
        private const int AgenciaId = 936468;
        private readonly SqlServerFixture _db;

        public AnunciantesCadastroTests(SqlServerFixture db) => _db = db;

        private static string Mascara(string c) => $"{c[..2]}.{c[2..5]}.{c[5..8]}/{c[8..12]}-{c[12..]}";

        private async Task<(WlApiFactory Factory, System.Net.Http.HttpClient Cliente)> AbrirAsync()
        {
            await Seed.AfiliadaAsync(Tenant);
            var email = $"sup68{Guid.NewGuid():N}"[..20] + "@exemplo.com";
            await Seed.OperadorAsync(Tenant, email, new[] { "ClienteGerenciar" });
            var factory = new WlApiFactory(_db, Tenant);
            return (factory, await factory.ClienteAutenticadoAsync(email, Seed.SenhaPadrao));
        }

        private static object Anunciante(string cnpj, string telefone) => new
        {
            cnpj = Mascara(cnpj), nome = "Anunciante 68", razaoSocial = "Anunciante Sessenta e Oito Ltda",
            cidade = "Sao Paulo", uf = "SP", telefone, prazoPagamento = 30, descontoNegociado = 0m
        };

        [Fact]
        public async Task Cadastro_manda_ao_Core_codigo_que_comeca_com_letra()
        {
            var (factory, cliente) = await AbrirAsync();
            using (factory)
            {
                var resposta = await cliente.PostAsJsonAsync("/api/wl/anunciantes",
                    Anunciante(ProspeccaoCarteiraTests.Cnpj(Tenant, 1), "(11) 98765-4321"));

                resposta.StatusCode.Should().Be(HttpStatusCode.OK, await resposta.Content.ReadAsStringAsync());
                var corpo = JsonDocument.Parse(factory.Core.Requisicoes.Should().ContainSingle().Subject.Corpo).RootElement;
                var codigo = corpo.EnumerateObject().Single(p => p.Name.Equals("Codigo", StringComparison.OrdinalIgnoreCase))
                    .Value.GetString();
                codigo.Should().MatchRegex("^W[A-Z0-9]{5}$");
            }
        }

        [Fact]
        public async Task Cadastro_sem_telefone_e_recusado_sem_chamar_o_Core()
        {
            var (factory, cliente) = await AbrirAsync();
            using (factory)
            {
                var resposta = await cliente.PostAsJsonAsync("/api/wl/anunciantes",
                    Anunciante(ProspeccaoCarteiraTests.Cnpj(Tenant, 2), null));

                resposta.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await resposta.Content.ReadAsStringAsync()).Should().Contain("telefone");
                factory.Core.Requisicoes.Should().BeEmpty();
            }
        }

        [Fact]
        public async Task Venda_direta_acha_a_agencia_com_CNPJ_em_formato_diferente_do_da_afiliada()
        {
            await Seed.AfiliadaAsync(Tenant);
            var cnpj = ProspeccaoCarteiraTests.Cnpj(Tenant, 3);
            using (var ctx = new VeiculandoDataContext())
            {
                // Afiliada com máscara, agência só com dígitos (o contrário também acontece em produção).
                await ctx.Database.ExecuteSqlCommandAsync("UPDATE Afiliada SET Cnpj = @p0 WHERE Id = @p1", Mascara(cnpj), Tenant);
                await ctx.Database.ExecuteSqlCommandAsync(@"
SET IDENTITY_INSERT Agencia ON;
INSERT INTO Agencia (Id, Nome, Cnpj, Email, AvaliacaoMedia, BonificacaoVolume, DataCadastro, DataAtualizacao, StatusExibicao)
VALUES (@p1, 'Venda Direta 68', @p0, 'vd68@exemplo.com', 0, 0, GETDATE(), GETDATE(), 1);
SET IDENTITY_INSERT Agencia OFF;", cnpj, AgenciaId);
            }

            try
            {
                using var ctx = new VeiculandoDataContext();
                var afiliada = await ctx.Afiliadas.SingleAsync(a => a.Id == Tenant);

                var (agencia, erro) = await new VendaDiretaProvisionamento(ctx)
                    .GarantirAgenciaAsync(afiliada, null, CancellationToken.None);

                erro.Should().BeNull();
                agencia.Id.Should().Be(AgenciaId);
            }
            finally
            {
                // O banco é compartilhado pela coleção: devolve a afiliada ao CNPJ do Seed.
                using var ctx = new VeiculandoDataContext();
                await ctx.Database.ExecuteSqlCommandAsync("DELETE FROM Agencia WHERE Id = @p0", AgenciaId);
                await ctx.Database.ExecuteSqlCommandAsync("UPDATE Afiliada SET Cnpj = '00000000000191' WHERE Id = @p0", Tenant);
            }
        }
    }
}
