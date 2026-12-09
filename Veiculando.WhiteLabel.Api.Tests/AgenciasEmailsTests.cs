using System;
using System.Data.Entity;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    /// <summary>
    /// VEI-RD-184: e-mail comercial e e-mail financeiro da agência, por exibidora. Ficam no
    /// vínculo AfiliadaAgencia, porque a Agencia é compartilhada entre exibidoras.
    /// </summary>
    [Collection(DatabaseCollection.Nome)]
    public class AgenciasEmailsTests
    {
        private const int Tenant = 9471;
        private readonly SqlServerFixture _db;

        public AgenciasEmailsTests(SqlServerFixture db) => _db = db;

        private static HttpResponseMessage CoreOk(int id) => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"success\":true,\"data\":{\"result\":{\"id\":" + id + "}}}", Encoding.UTF8, "application/json")
        };

        private async Task<(WlApiFactory factory, HttpClient cliente)> EntrarAsync()
        {
            await Seed.AfiliadaAsync(Tenant);
            var email = $"rd184{Guid.NewGuid():N}"[..20] + "@exemplo.com";
            await Seed.OperadorAsync(Tenant, email, new[] { "ClienteGerenciar" });
            var factory = new WlApiFactory(_db, Tenant);
            return (factory, await factory.ClienteAutenticadoAsync(email, Seed.SenhaPadrao));
        }

        private static async Task<JsonElement> DetalheAsync(HttpClient cliente, int agencia)
        {
            var resposta = await cliente.GetAsync($"/api/wl/agencias/{agencia}");
            var corpo = await resposta.Content.ReadAsStringAsync();
            resposta.StatusCode.Should().Be(HttpStatusCode.OK, corpo);
            return JsonDocument.Parse(corpo).RootElement;
        }

        /// <summary>Agência com vínculo ativo nesta exibidora, sem e-mails no vínculo.</summary>
        private static async Task<int> AgenciaVinculadaAsync(int tenant, string cnpj, string email)
        {
            using var ctx = new VeiculandoDataContext();
            var agencia = await ctx.Database.SqlQuery<int>(@"
INSERT INTO Agencia (Nome, Cnpj, Email, AvaliacaoMedia, BonificacaoVolume, DataCadastro, DataAtualizacao, StatusExibicao)
VALUES (@p0, @p1, @p2, 0, 0, GETDATE(), GETDATE(), 1);
DECLARE @id int = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO AfiliadaAgencia (IdAfiliada, IdAgencia, FonteOrigem, Status, DataVinculo, DataCadastro, DataAtualizacao, StatusExibicao)
VALUES (@p3, @id, 0, 1, GETDATE(), GETDATE(), GETDATE(), 1);
SELECT @id;", $"Agencia {tenant}", cnpj, email, tenant).SingleAsync();
            return agencia;
        }

        private static string Texto(JsonElement e, string campo) =>
            e.GetProperty(campo).ValueKind == JsonValueKind.Null ? null : e.GetProperty(campo).GetString();

        [Fact]
        public async Task Vinculo_sem_emails_mostra_o_email_da_agencia_como_comercial()
        {
            var (factory, cliente) = await EntrarAsync();
            using var _ = factory;
            var agencia = await AgenciaVinculadaAsync(Tenant, ProspeccaoCarteiraTests.Cnpj(Tenant, 1), "contato@agencia184.com");

            var detalhe = await DetalheAsync(cliente, agencia);

            Texto(detalhe, "emailComercial").Should().Be("contato@agencia184.com");
            Texto(detalhe, "emailFinanceiro").Should().BeNull();
        }

        [Fact]
        public async Task Edicao_grava_os_dois_emails_no_vinculo_e_nao_na_agencia()
        {
            var (factory, cliente) = await EntrarAsync();
            using var _ = factory;
            var agencia = await AgenciaVinculadaAsync(Tenant, ProspeccaoCarteiraTests.Cnpj(Tenant, 2), "contato@agencia184b.com");
            factory.Core.Responder = _ => CoreOk(agencia);

            var resposta = await cliente.PutAsJsonAsync($"/api/wl/agencias/{agencia}", new
            {
                bonificacaoVolume = 0.1m,
                emailComercial = " comercial@agencia184b.com ",
                emailFinanceiro = "financeiro@agencia184b.com"
            });
            resposta.StatusCode.Should().Be(HttpStatusCode.OK, await resposta.Content.ReadAsStringAsync());

            var detalhe = await DetalheAsync(cliente, agencia);
            Texto(detalhe, "emailComercial").Should().Be("comercial@agencia184b.com");
            Texto(detalhe, "emailFinanceiro").Should().Be("financeiro@agencia184b.com");
            Texto(detalhe, "email").Should().Be("contato@agencia184b.com");

            // Vazio apaga o financeiro; nulo mantém o comercial.
            (await cliente.PutAsJsonAsync($"/api/wl/agencias/{agencia}", new
            {
                bonificacaoVolume = 0.1m,
                emailFinanceiro = ""
            })).StatusCode.Should().Be(HttpStatusCode.OK);

            using var ctx = new VeiculandoDataContext();
            var vinculo = await ctx.AfiliadaAgencias.AsNoTracking()
                .SingleAsync(v => v.IdAfiliada == Tenant && v.IdAgencia == agencia);
            vinculo.EmailComercial.Should().Be("comercial@agencia184b.com");
            vinculo.EmailFinanceiro.Should().BeNull();
        }

        [Fact]
        public async Task Email_financeiro_invalido_responde_400_sem_chamar_o_core()
        {
            var (factory, cliente) = await EntrarAsync();
            using var _ = factory;
            var agencia = await AgenciaVinculadaAsync(Tenant, ProspeccaoCarteiraTests.Cnpj(Tenant, 3), "contato@agencia184c.com");

            var resposta = await cliente.PutAsJsonAsync($"/api/wl/agencias/{agencia}", new
            {
                bonificacaoVolume = 0m,
                emailFinanceiro = "financeiro-sem-arroba"
            });

            resposta.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await resposta.Content.ReadAsStringAsync()).Should().Contain("E-mail financeiro inválido");
            factory.Core.Requisicoes.Should().BeEmpty();
        }

        [Fact]
        public async Task Lista_traz_os_emails_do_vinculo()
        {
            var (factory, cliente) = await EntrarAsync();
            using var _ = factory;
            var cnpj = ProspeccaoCarteiraTests.Cnpj(Tenant, 4);
            var agencia = await AgenciaVinculadaAsync(Tenant, cnpj, "contato@agencia184d.com");
            using (var ctx = new VeiculandoDataContext())
            {
                var vinculo = await ctx.AfiliadaAgencias.SingleAsync(v => v.IdAfiliada == Tenant && v.IdAgencia == agencia);
                vinculo.DefinirEmails("comercial@agencia184d.com", "financeiro@agencia184d.com");
                await ctx.SaveChangesAsync();
            }

            var corpo = await cliente.GetStringAsync($"/api/wl/agencias?busca={cnpj}");

            corpo.Should().Contain("financeiro@agencia184d.com").And.Contain("comercial@agencia184d.com");
        }
    }
}
