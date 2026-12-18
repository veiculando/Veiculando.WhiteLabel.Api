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

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>VEI-RD-199: aba Checking do App. Só fotos aprovadas desta exibidora, no escopo da sessão.</summary>
[Collection(DatabaseCollection.Nome)]
public sealed class AppCheckingTests
{
    private readonly SqlServerFixture _db;
    public AppCheckingTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Checking_da_campanha_mostra_so_fotos_aprovadas_e_gera_o_pdf()
    {
        const int tenant = 8948;
        const string email = "checking-8948@exemplo.com";
        const string operador = "op-chk-8948@exemplo.com";
        var peca = await AppCampaignsTests.PrepareAsync(tenant, email, "P-CHK-8948", 8948);
        await AppCampaignsTests.ApproveAsync(tenant, email);
        await Seed.OperadorAsync(tenant, operador, new[] { "CheckingGerenciar", "PedidoInsercaoGerenciar" });
        await Seed.InsercaoAsync(tenant, "PICHK8948", peca);
        await Seed.ServicoCoreAsync(tenant);

        using var factory = new WlApiFactory(_db, tenant);
        using var exibidora = await factory.ClienteAutenticadoAsync(operador, Seed.SenhaPadrao);
        using var app = await AppCampaignsTests.AppClientAsync(factory, email);

        // A exibidora envia a foto do checking pelo painel.
        var itens = await exibidora.GetFromJsonAsync<JsonElement>("/api/wl/checking/pi/PICHK8948/itens");
        var idItem = itens[0].GetProperty("idPedidoItem").GetInt32();
        using (var conteudo = new MultipartFormDataContent())
        {
            var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
            var arquivo = new ByteArrayContent(jpeg);
            arquivo.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            conteudo.Add(arquivo, "foto", "comprovacao.jpg");
            (await exibidora.PostAsync($"/api/wl/checking/enviar-foto/{idItem}", conteudo)).EnsureSuccessStatusCode();
        }
        int fotoId;
        using (var ctx = new VeiculandoDataContext())
            fotoId = await ctx.CheckingFotos.Where(f => f.IdPedidoItem == idItem).Select(f => f.Id).SingleAsync();

        // Ainda em triagem: a peça aparece, sem foto; e a foto não abre pelo App.
        using (var antes = JsonDocument.Parse(await app.GetStringAsync("/api/wl/app/campaigns/CAMP1/checking")))
        {
            var item = antes.RootElement.GetProperty("pecas").EnumerateArray().Single(p => p.GetProperty("idPedidoItem").GetInt32() == idItem);
            item.GetProperty("codigo").GetString().Should().Be("P-CHK-8948");
            item.GetProperty("fotos").GetArrayLength().Should().Be(0, "foto não aprovada não é comprovação");
            antes.RootElement.GetProperty("comprovadas").GetInt32().Should().Be(0);
        }
        (await app.GetAsync($"/api/wl/app/campaigns/CAMP1/checking/fotos/{fotoId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Aprovada pela exibidora: entra na aba e abre a imagem.
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync("UPDATE dbo.CheckingFoto SET Status = 1 WHERE Id = @p0", fotoId);
        using (var depois = JsonDocument.Parse(await app.GetStringAsync("/api/wl/app/campaigns/CAMP1/checking")))
        {
            var item = depois.RootElement.GetProperty("pecas").EnumerateArray().Single(p => p.GetProperty("idPedidoItem").GetInt32() == idItem);
            item.GetProperty("fotos").EnumerateArray().Single().GetProperty("id").GetInt32().Should().Be(fotoId);
            depois.RootElement.GetProperty("comprovadas").GetInt32().Should().Be(1);
        }
        var foto = await app.GetAsync($"/api/wl/app/campaigns/CAMP1/checking/fotos/{fotoId}");
        foto.StatusCode.Should().Be(HttpStatusCode.OK, await foto.Content.ReadAsStringAsync());
        foto.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await foto.Content.ReadAsByteArrayAsync()).Take(2).Should().Equal(0xFF, 0xD8);

        var pdf = await app.GetAsync("/api/wl/app/campaigns/CAMP1/checking/pdf");
        pdf.StatusCode.Should().Be(HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        pdf.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        System.Text.Encoding.ASCII.GetString((await pdf.Content.ReadAsByteArrayAsync()).Take(4).ToArray()).Should().Be("%PDF");

        // Fora do escopo: campanha que não existe e foto de outra campanha respondem 404.
        (await app.GetAsync("/api/wl/app/campaigns/NAO-EXISTE/checking")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.GetAsync("/api/wl/app/campaigns/NAO-EXISTE/checking/fotos/" + fotoId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
