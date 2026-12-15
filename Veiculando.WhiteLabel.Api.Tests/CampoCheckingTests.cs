using System;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.OrdensServico;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Services;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

// VEI-RD-141d. Checking de campo: arquivo no storage privado WL, regra do Core.
[Collection(DatabaseCollection.Nome)]
public class CampoCheckingTests
{
    private const int Afiliada = 9873;
    // Dentro da janela de HoraCampo (30 dias): relativa ao dia do teste, em segundos inteiros.
    private static readonly DateTimeOffset Hora = DateTimeOffset.FromUnixTimeSeconds(
        DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds()).ToOffset(TimeSpan.FromHours(-3));
    private readonly SqlServerFixture _db;
    public CampoCheckingTests(SqlServerFixture db) => _db = db;

    private async Task<(WlApiFactory Factory, HttpClient Client, int Operador, int Peca)> Preparar(string sufixo)
    {
        var local = await Seed.LocalAsync(Afiliada, "LC" + sufixo);
        var peca = await Seed.PecaAsync(local, "PC" + sufixo);
        var factory = new WlApiFactory(_db, Afiliada);
        var (op, client) = await Operador(factory, sufixo);
        return (factory, client, op, peca);
    }

    private static async Task<(int Operador, HttpClient Client)> Operador(WlApiFactory factory, string sufixo)
    {
        using var ctx = new VeiculandoDataContext();
        var email = $"checking-{sufixo}@exemplo.com";
        await ctx.Database.ExecuteSqlCommandAsync(Seed.GarantirPerfilPadraoSql + @"
INSERT Usuario (Nome, Email, Senha, StatusAprovacao, Acessos, DataUltimoLogin,
 EmailConfirmado, DataCadastro, DataAtualizacao, StatusExibicao, IdPerfil)
VALUES ('Campo', @p0, @p1, 1, 0, GETUTCDATE(), 1, GETUTCDATE(), GETUTCDATE(), 1, 1);
INSERT Usuario_Operador (Id, IdAfiliada, Colador, Fiscal) VALUES (SCOPE_IDENTITY(), @p2, 1, 1);",
            email, SenhaUsuarioCore.Hash(Seed.SenhaPadrao), Afiliada);
        var op = await ctx.Database.SqlQuery<int>("SELECT Id FROM Usuario WHERE Email=@p0", email).SingleAsync();
        var client = factory.ClienteAnonimo();
        var login = await client.PostAsJsonAsync("/api/wl/campo/auth/login", new { email, senha = Seed.SenhaPadrao });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (op, client);
    }

    // Ordem iniciada no periodo 1; com colar, a peca ja tem a colagem marcada.
    private static async Task<int> Ordem(HttpClient client, int operador, int pecaId, bool colar = true, DateTimeOffset? hora = null)
    {
        await Seed.AfiliadaAsync(Afiliada);
        await Seed.PeriodoPadraoAsync();
        int id;
        using (var ctx = new VeiculandoDataContext())
        {
            var peca = await ctx.Pecas.Include(p => p.Local.Cidade).SingleAsync(p => p.Id == pecaId);
            var ordem = new OrdemServico(await ctx.Afiliadas.FindAsync(Afiliada), await ctx.Periodos.FindAsync(1),
                3000 + await ctx.OrdensServico.CountAsync(o => o.IdAfiliada == Afiliada),
                new[] { peca.Local.Cidade }, new[] { peca }, await ctx.Usuarios.FindAsync(1));
            ordem.DefinirAtribuidos(operador, operador);
            ctx.OrdensServico.Add(ordem);
            await ctx.SaveChangesAsync();
            id = ordem.Id;
        }
        var corpo = new { idCliente = Guid.NewGuid(), hora = hora ?? Hora, latitude = -23.55, longitude = -46.63 };
        (await client.PostAsJsonAsync($"/api/wl/campo/ordens/{id}/iniciar", corpo)).EnsureSuccessStatusCode();
        if (colar)
            (await client.PostAsJsonAsync($"/api/wl/campo/ordens/{id}/pecas/{pecaId}/colagem",
                corpo with { idCliente = Guid.NewGuid() })).EnsureSuccessStatusCode();
        return id;
    }

    // PI da afiliada no periodo da ordem, ligado a peca por PecaPeriodoStatus, com o item de checking.
    private static async Task<int> ItemDeChecking(int pecaId, string codigo, bool comItem = true)
    {
        var piId = await Seed.InsercaoAsync(Afiliada, codigo, pecaId);
        using var ctx = new VeiculandoDataContext();
        await ctx.Database.ExecuteSqlCommandAsync(@"UPDATE PedidoItem SET IdPeriodo=1
            WHERE Id IN (SELECT IdPedidoItem FROM PedidoInsercaoItem WHERE IdPedidoInsercao=@p0);
            INSERT PecaPeriodoStatus (IdPeca, IdPeriodo, Status, IdPedidoInsercao) VALUES (@p1, 1, 0, @p0);",
            piId, pecaId);
        var pi = await ctx.PedidosInsercao.Include(x => x.Pedido)
            .Include(x => x.Itens.Select(i => i.PedidoItem.Peca.Local)).SingleAsync(x => x.Id == piId);
        if (!comItem) return pi.Itens.Single().IdPedidoItem;
        var user = await ctx.Usuarios.FindAsync(1);
        var checking = new Veiculando.Domain.Entities.Checking(pi, user);
        var item = new Veiculando.Domain.Entities.CheckingItem(checking, pi.Itens.Single(), user);
        ctx.Checkings.Add(checking);
        await ctx.SaveChangesAsync();
        return item.IdPedidoItem;
    }

    private static MultipartFormDataContent Foto(Guid idCliente, bool comPosicao = true, DateTimeOffset? hora = null,
        string latitude = "-23.55")
    {
        var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jX1sAAAAASUVORK5CYII="));
        bytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(bytes, "foto", "foto.png");
        form.Add(new StringContent(idCliente.ToString()), "idCliente");
        form.Add(new StringContent((hora ?? Hora).ToString("O", CultureInfo.InvariantCulture)), "hora");
        if (comPosicao)
        {
            form.Add(new StringContent(latitude), "latitude");
            form.Add(new StringContent("-46.63"), "longitude");
        }
        form.Add(new StringContent("Pixel 8"), "modelo");
        form.Add(new StringContent("Android 15"), "sistema");
        form.Add(new StringContent("1.0.3"), "versaoApp");
        return form;
    }

    private static async Task<string> Codigo(HttpResponseMessage resp)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString();
    }

    [Fact]
    public async Task Foto_e_colagem_longe_do_local_sao_recusadas_sem_subir_arquivo()
    {
        // VEI-RD-185: o local fica em -23.55/-46.63; -23.56 fica a ~1,1 km.
        var (factory, client, op, peca) = await Preparar("longe");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKLONGE");

        using var form = Foto(Guid.NewGuid(), latitude: "-23.56");
        var recusa = await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form);
        recusa.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var corpo = await recusa.Content.ReadFromJsonAsync<JsonElement>();
        corpo.GetProperty("codigo").GetString().Should().Be(RecusaCampo.LongeDoLocal);
        // O APK antigo mostra a message: precisa explicar o motivo.
        corpo.GetProperty("message").GetString().Should().Contain("longe do local");
        factory.Uploads.Files.Should().BeEmpty();

        var semColagem = await Ordem(client, op, peca, colar: false);
        var longe = new { idCliente = Guid.NewGuid(), hora = Hora, latitude = -23.56, longitude = -46.63 };
        (await Codigo(await client.PostAsJsonAsync($"/api/wl/campo/ordens/{semColagem}/pecas/{peca}/colagem", longe)))
            .Should().Be(RecusaCampo.LongeDoLocal);
    }

    [Fact]
    public async Task Fiscal_grava_foto_no_storage_e_no_core_e_repeticao_devolve_o_mesmo_corpo()
    {
        var (factory, client, op, peca) = await Preparar("ok");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        var idItem = await ItemDeChecking(peca, "CKOK");
        var idCliente = Guid.NewGuid();
        var rota = $"/api/wl/campo/ordens/{id}/pecas/{peca}/checking";

        using var form = Foto(idCliente);
        var resp = await client.PostAsync(rota, form);
        var texto = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, texto);
        var dto = JsonDocument.Parse(texto).RootElement;
        dto.GetProperty("hora").GetDateTimeOffset().Should().Be(Hora);
        dto.GetProperty("ordem").GetProperty("estado").GetString()
            .Should().Be(StatusOrdemServicoEnum.Concluida.NomeNoCampo());

        var arquivo = factory.Uploads.Files.Should().ContainSingle().Subject;
        arquivo.Key.Should().MatchRegex($"^tenant-{Afiliada}/checking/{idItem}/wl-[a-f0-9]{{32}}\\.png$");
        arquivo.Value.Pending.Should().BeFalse("o pipeline confirma o arquivo depois do banco");
        using (var ctx = new VeiculandoDataContext())
        {
            var foto = await ctx.CheckingFotos.Include(x => x.CheckingItem).SingleAsync(x => x.IdClienteAcao == idCliente);
            // VEI-RD-171e: a foto vai tambem ao FileServer legado, e UrlArquivo e a URL publica.
            var legado = factory.FileServer.Conteudos.Should().ContainSingle().Subject;
            legado.Key.Should().MatchRegex(@"^checking/exib/[a-z0-9\-_]+/[a-z0-9\-_]+_\d+\.png$");
            legado.Value.Should().Equal(arquivo.Value.Bytes);
            foto.UrlArquivo.Should().Be("https://file.veiculando.com.br/conteudo/" + legado.Key);
            foto.IdPedidoItem.Should().Be(idItem);
            foto.DataCapturaAparelho.Should().Be(Hora);
            foto.ModeloAparelho.Should().Be("Pixel 8");
            foto.SistemaAparelho.Should().Be("Android 15");
            foto.VersaoApp.Should().Be("1.0.3");
            foto.IdOperadorCampo.Should().Be(op);
            foto.IdOrdemServicoCampo.Should().Be(id);
            foto.Geolocalizacao.Latitude.Should().Be(-23.55);
            foto.CheckingItem.Status.Should().Be(StatusCheckingItemEnum.Recebido);
            var ordem = await ctx.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id);
            ordem.Pecas.Single().DataFotoCampo.Should().Be(Hora);
            ordem.Status.Should().Be(StatusOrdemServicoEnum.Concluida);
        }

        // VEI-SUP-71: a ordem devolve a foto que acabou de ser tirada, e a rota de imagem a serve.
        int idFoto;
        using (var ctx = new VeiculandoDataContext())
            idFoto = (await ctx.CheckingFotos.SingleAsync(x => x.IdClienteAcao == idCliente)).Id;
        var detalhe = await client.GetFromJsonAsync<JsonElement>($"/api/wl/campo/ordens/{id}");
        var pecaDto = detalhe.GetProperty("locais")[0].GetProperty("pecas")[0];
        pecaDto.GetProperty("fotoCampoUrl").GetString().Should().Be($"/api/wl/campo/imagens/checking/{idFoto}");
        pecaDto.GetProperty("fotoAnteriorUrl").ValueKind.Should().Be(JsonValueKind.Null, "a foto do periodo atual nao e a 'anterior'");
        var img = await client.GetAsync($"/api/wl/campo/imagens/checking/{idFoto}");
        img.StatusCode.Should().Be(HttpStatusCode.OK);
        (await img.Content.ReadAsByteArrayAsync()).Should().Equal(arquivo.Value.Bytes);

        using var repetido = Foto(idCliente);
        (await (await client.PostAsync(rota, repetido)).Content.ReadAsStringAsync()).Should().Be(texto);
        factory.Uploads.Files.Should().ContainSingle();
        using (var ctx = new VeiculandoDataContext())
            (await ctx.CheckingFotos.CountAsync(x => x.IdClienteAcao == idCliente)).Should().Be(1);
    }

    [Fact]
    public async Task Falha_do_fileserver_legado_mantem_a_foto_no_storage_wl()
    {
        var (factory, client, op, peca) = await Preparar("fsl");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKFSL");
        factory.FileServer.FalharUploadConteudo = true;
        var idCliente = Guid.NewGuid();

        using var form = Foto(idCliente);
        var resp = await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var arquivo = factory.Uploads.Files.Should().ContainSingle().Subject;
        using var ctx = new VeiculandoDataContext();
        (await ctx.CheckingFotos.SingleAsync(x => x.IdClienteAcao == idCliente)).UrlArquivo
            .Should().Be(WlUploadReferences.Prefix + arquivo.Key);
    }

    [Fact]
    public async Task Pre_condicoes_recusadas_nao_deixam_arquivo_nem_foto()
    {
        var (factory, client, op, peca) = await Preparar("rec");
        using var f = factory; using var c = client;

        var naoColada = await Ordem(client, op, peca, colar: false);
        await ItemDeChecking(peca, "CKREC");
        using (var form = Foto(Guid.NewGuid()))
            (await Codigo(await client.PostAsync($"/api/wl/campo/ordens/{naoColada}/pecas/{peca}/checking", form)))
                .Should().Be(RecusaCampo.PecaNaoColada);

        var semItemLocal = await Seed.LocalAsync(Afiliada, "LCREC2");
        var semItemPeca = await Seed.PecaAsync(semItemLocal, "PCREC2");
        var semItem = await Ordem(client, op, semItemPeca);
        await ItemDeChecking(semItemPeca, "CKREC2", comItem: false);
        using (var form = Foto(Guid.NewGuid()))
            (await Codigo(await client.PostAsync($"/api/wl/campo/ordens/{semItem}/pecas/{semItemPeca}/checking", form)))
                .Should().Be(RecusaCampo.CheckingIndisponivel);

        var historico = await Ordem(client, op, peca);
        using (var ctx = new VeiculandoDataContext())
        {
            (await ctx.OrdensServico.FindAsync(historico)).Desatribuir(op);
            await ctx.SaveChangesAsync();
        }
        using (var form = Foto(Guid.NewGuid()))
            (await Codigo(await client.PostAsync($"/api/wl/campo/ordens/{historico}/pecas/{peca}/checking", form)))
                .Should().Be(RecusaCampo.SomenteHistorico);

        factory.Uploads.Files.Should().BeEmpty();
        using var verifica = new VeiculandoDataContext();
        (await verifica.CheckingFotos.CountAsync(x => x.IdOperadorCampo == op)).Should().Be(0);
    }

    // VEI-RD-138b: a foto que ficou horas na fila do aparelho guarda a hora da captura,
    // nao a do envio, e os metadados vem do corpo (sem EXIF).
    [Fact]
    public async Task Foto_que_ficou_horas_na_fila_guarda_a_hora_da_captura()
    {
        var (factory, client, op, peca) = await Preparar("fila");
        using var f = factory; using var c = client;
        var colagem = Hora.AddHours(-22);
        var captura = Hora.AddHours(-20);
        var id = await Ordem(client, op, peca, hora: colagem);
        await ItemDeChecking(peca, "CKFILA");
        var idCliente = Guid.NewGuid();
        var antesDoEnvio = DateTimeOffset.UtcNow;

        using var form = Foto(idCliente, hora: captura);
        var resp = await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hora").GetDateTimeOffset().Should().Be(captura);
        using var ctx = new VeiculandoDataContext();
        var foto = await ctx.CheckingFotos.SingleAsync(x => x.IdClienteAcao == idCliente);
        foto.DataCapturaAparelho.Should().Be(captura);
        foto.DataCapturaAparelho.Should().BeBefore(antesDoEnvio.AddHours(-19));
        foto.ModeloAparelho.Should().Be("Pixel 8");
        foto.Geolocalizacao.Longitude.Should().Be(-46.63);
        (await ctx.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id))
            .Pecas.Single().DataFotoCampo.Should().Be(captura);
    }

    // VEI-RD-144a: foto tirada e enfileirada antes do cancelamento da ordem chega depois:
    // recusa definitiva antes do upload, sem arquivo e sem foto no Core.
    [Fact]
    public async Task Foto_enfileirada_antes_do_cancelamento_e_recusada_sem_arquivo()
    {
        var (factory, client, op, peca) = await Preparar("canc");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKCANC");
        var capturadaAntes = Hora.AddMinutes(30);
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync("UPDATE OrdemServico SET Status=@p0 WHERE Id=@p1",
                (int)StatusOrdemServicoEnum.Cancelada, id);

        using (var form = Foto(Guid.NewGuid(), hora: capturadaAntes))
            (await Codigo(await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form)))
                .Should().Be(RecusaCampo.OrdemCancelada);

        factory.Uploads.Files.Should().BeEmpty();
        factory.FileServer.Conteudos.Should().BeEmpty();
        using var verifica = new VeiculandoDataContext();
        (await verifica.CheckingFotos.CountAsync(x => x.IdOrdemServicoCampo == id)).Should().Be(0);
        (await verifica.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id))
            .Pecas.Single().DataFotoCampo.Should().BeNull();
    }

    [Fact]
    public async Task Ordem_invisivel_e_404_corpo_invalido_e_400_e_id_reutilizado_e_recusado()
    {
        var (factory, client, op, peca) = await Preparar("inv");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKINV");

        using (var form = Foto(Guid.NewGuid()))
            (await client.PostAsync($"/api/wl/campo/ordens/999999/pecas/{peca}/checking", form))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var form = Foto(Guid.NewGuid(), comPosicao: false))
            (await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        factory.Uploads.Files.Should().BeEmpty();

        // O UUID da colagem nao serve; o de um checking gravado so serve para a mesma peca e ordem.
        var idCliente = Guid.NewGuid();
        using (var form = Foto(idCliente))
            (await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form)).EnsureSuccessStatusCode();
        var outra = await Ordem(client, op, peca);
        using (var form = Foto(idCliente))
            (await Codigo(await client.PostAsync($"/api/wl/campo/ordens/{outra}/pecas/{peca}/checking", form)))
                .Should().Be(Veiculando.WhiteLabel.Api.Controllers.CampoControllerBase.IdClienteReutilizado);

        client.DefaultRequestHeaders.Authorization = null;
        using (var form = Foto(Guid.NewGuid()))
            (await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Corrida_com_o_mesmo_id_cliente_devolve_a_foto_gravada_e_apaga_o_arquivo_perdedor()
    {
        var (factory, client, op, peca) = await Preparar("cor");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKCOR");
        var idCliente = Guid.NewGuid();
        var rota = $"/api/wl/campo/ordens/{id}/pecas/{peca}/checking";
        string vencedora = null;
        var disparado = false;
        // A segunda requisicao grava inteira enquanto a primeira esta no upload.
        factory.Uploads.AntesDoPut = async () =>
        {
            if (disparado) return;
            disparado = true;
            using var form = Foto(idCliente);
            var resp = await client.PostAsync(rota, form);
            vencedora = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, vencedora);
        };

        using var primeira = Foto(idCliente);
        var perdedora = await client.PostAsync(rota, primeira);
        var texto = await perdedora.Content.ReadAsStringAsync();
        perdedora.StatusCode.Should().Be(HttpStatusCode.OK, texto);
        texto.Should().Be(vencedora);
        factory.Uploads.Files.Should().ContainSingle();
        using var ctx = new VeiculandoDataContext();
        (await ctx.CheckingFotos.CountAsync(x => x.IdClienteAcao == idCliente)).Should().Be(1);
    }

    [Fact]
    public async Task Ordem_alterada_durante_a_gravacao_e_reaplicada()
    {
        var (factory, client, op, peca) = await Preparar("cnc");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKCNC");
        var interceptor = new AlteraOrdemAntesDoUpdate(_db.ConnectionString, id);
        System.Data.Entity.Infrastructure.Interception.DbInterception.Add(interceptor);
        try
        {
            using var form = Foto(Guid.NewGuid());
            var resp = await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        }
        finally
        {
            System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(interceptor);
        }
        interceptor.Disparos.Should().Be(1, "a primeira gravacao precisa ter colidido no TimeStamp");
        using var ctx = new VeiculandoDataContext();
        (await ctx.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id)).Pecas.Single()
            .DataFotoCampo.Should().Be(Hora);
        factory.Uploads.Files.Should().ContainSingle();
    }

    // VEI-RD-171: a ordem muda antes de toda gravacao; esgotadas as 3 tentativas, 409 sem gravar a foto.
    [Fact]
    public async Task Ordem_alterada_em_todas_as_tentativas_devolve_409()
    {
        var (factory, client, op, peca) = await Preparar("cne");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKCNE");
        var idCliente = Guid.NewGuid();
        var interceptor = new AlteraOrdemAntesDoUpdate(_db.ConnectionString, id, sempre: true);
        System.Data.Entity.Infrastructure.Interception.DbInterception.Add(interceptor);
        HttpResponseMessage resp;
        try
        {
            using var form = Foto(idCliente);
            resp = await client.PostAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/checking", form);
        }
        finally
        {
            System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(interceptor);
        }
        var texto = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, texto);
        texto.Should().Contain("campo.ordem_alterada");
        interceptor.Disparos.Should().Be(3, "cada tentativa colide no TimeStamp");
        using var ctx = new VeiculandoDataContext();
        (await ctx.CheckingFotos.CountAsync(x => x.IdClienteAcao == idCliente)).Should().Be(0);
        (await ctx.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id)).Pecas.Single()
            .DataFotoCampo.Should().BeNull();
    }

    // Na primeira gravacao da ordem, outra conexao muda a linha antes do UPDATE:
    // o TimeStamp nao confere e o EF lanca DbUpdateConcurrencyException.
    private sealed class AlteraOrdemAntesDoUpdate
        : System.Data.Entity.Infrastructure.Interception.DbCommandInterceptor
    {
        private readonly string _conexao;
        private readonly int _id;
        private readonly bool _sempre;
        public int Disparos { get; private set; }
        public AlteraOrdemAntesDoUpdate(string conexao, int id, bool sempre = false) =>
            (_conexao, _id, _sempre) = (conexao, id, sempre);

        public override void ReaderExecuting(System.Data.Common.DbCommand command,
            System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<System.Data.Common.DbDataReader> ctx) =>
            Alterar(command);

        public override void NonQueryExecuting(System.Data.Common.DbCommand command,
            System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<int> ctx) =>
            Alterar(command);

        private void Alterar(System.Data.Common.DbCommand command)
        {
            if ((Disparos > 0 && !_sempre) || !command.CommandText.TrimStart().StartsWith("UPDATE [dbo].[OrdemServico]")) return;
            Disparos++;
            using var conexao = new System.Data.SqlClient.SqlConnection(_conexao);
            conexao.Open();
            using var cmd = new System.Data.SqlClient.SqlCommand(
                "UPDATE OrdemServico SET DataAtualizacao = SYSUTCDATETIME() WHERE Id = @id", conexao);
            cmd.Parameters.AddWithValue("@id", _id);
            cmd.ExecuteNonQuery();
        }
    }

    // VEI-RD-143: ordem com duas pecas (nao conclui na primeira foto), a primeira
    // colada pelo operador e o segundo operador como Responsavel, tambem fiscal atual.
    private async Task<(WlApiFactory Factory, HttpClient Fiscal, HttpClient Responsavel, int Id, int Peca, int Fiscal1)>
        DoisFiscais(string sufixo)
    {
        var (factory, client, op, peca) = await Preparar(sufixo);
        var (op2, client2) = await Operador(factory, sufixo + "2");
        var outra = await Seed.PecaAsync(await Seed.LocalAsync(Afiliada, "LD" + sufixo), "PD" + sufixo);
        await Seed.AfiliadaAsync(Afiliada);
        await Seed.PeriodoPadraoAsync();
        int id;
        using (var ctx = new VeiculandoDataContext())
        {
            var pecas = await ctx.Pecas.Include(p => p.Local.Cidade).Where(p => p.Id == peca || p.Id == outra).ToListAsync();
            var ordem = new OrdemServico(await ctx.Afiliadas.FindAsync(Afiliada), await ctx.Periodos.FindAsync(1),
                3000 + await ctx.OrdensServico.CountAsync(o => o.IdAfiliada == Afiliada),
                pecas.Select(p => p.Local.Cidade).Distinct().ToArray(), pecas.ToArray(), await ctx.Usuarios.FindAsync(1));
            ordem.DefinirAtribuidos(op, op);
            ctx.OrdensServico.Add(ordem);
            await ctx.SaveChangesAsync();
            id = ordem.Id;
        }
        var corpo = new { idCliente = Guid.NewGuid(), hora = Hora, latitude = -23.55, longitude = -46.63 };
        (await client.PostAsJsonAsync($"/api/wl/campo/ordens/{id}/iniciar", corpo)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/wl/campo/ordens/{id}/pecas/{peca}/colagem",
            corpo with { idCliente = Guid.NewGuid() })).EnsureSuccessStatusCode();
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync("UPDATE OrdemServico SET IdResponsavel=@p0 WHERE Id=@p1", op2, id);
        await ItemDeChecking(peca, "CK" + sufixo);
        return (factory, client, client2, id, peca, op);
    }

    [Fact]
    public async Task Primeiro_autor_vale_outro_fiscal_e_recusado_e_o_mesmo_autor_segue_enviando()
    {
        var (factory, fiscal, responsavel, id, peca, op) = await DoisFiscais("aut");
        using var f = factory; using var c1 = fiscal; using var c2 = responsavel;
        var rota = $"/api/wl/campo/ordens/{id}/pecas/{peca}/checking";

        using (var form = Foto(Guid.NewGuid()))
            (await fiscal.PostAsync(rota, form)).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var form = Foto(Guid.NewGuid()))
            (await Codigo(await responsavel.PostAsync(rota, form))).Should().Be(RecusaCampo.CheckingJaRealizado);
        factory.Uploads.Files.Should().ContainSingle("a recusa sai antes do upload");
        using (var form = Foto(Guid.NewGuid()))
            (await fiscal.PostAsync(rota, form)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var ctx = new VeiculandoDataContext();
        (await ctx.CheckingFotos.CountAsync(x => x.IdOrdemServicoCampo == id)).Should().Be(2);
        (await ctx.CheckingCampoAutores.SingleAsync(a => a.IdOrdemServico == id)).IdOperador.Should().Be(op);
    }

    [Fact]
    public async Task Dois_fiscais_enviando_ao_mesmo_tempo_so_o_primeiro_persistido_vale()
    {
        var (factory, fiscal, responsavel, id, peca, _) = await DoisFiscais("con");
        using var f = factory; using var c1 = fiscal; using var c2 = responsavel;
        var rota = $"/api/wl/campo/ordens/{id}/pecas/{peca}/checking";
        // As duas requisicoes passam da verificacao previa e so seguem juntas para a gravacao.
        var chegaram = 0;
        var juntas = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Uploads.AntesDoPut = async () =>
        {
            if (Interlocked.Increment(ref chegaram) == 2) juntas.TrySetResult();
            await juntas.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };

        using var form1 = Foto(Guid.NewGuid());
        using var form2 = Foto(Guid.NewGuid());
        var respostas = await Task.WhenAll(fiscal.PostAsync(rota, form1), responsavel.PostAsync(rota, form2));

        respostas.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        var recusada = respostas.Single(r => r.StatusCode != HttpStatusCode.OK);
        (await Codigo(recusada)).Should().Be(RecusaCampo.CheckingJaRealizado);
        factory.Uploads.Files.Should().ContainSingle("o arquivo do perdedor e apagado");
        using var ctx = new VeiculandoDataContext();
        (await ctx.CheckingFotos.CountAsync(x => x.IdOrdemServicoCampo == id)).Should().Be(1);
        (await ctx.CheckingCampoAutores.CountAsync(a => a.IdOrdemServico == id)).Should().Be(1);
    }

    [Fact]
    public async Task Falha_do_storage_e_503_sem_foto_e_permite_reenviar()
    {
        var (factory, client, op, peca) = await Preparar("sto");
        using var f = factory; using var c = client;
        var id = await Ordem(client, op, peca);
        await ItemDeChecking(peca, "CKSTO");
        var idCliente = Guid.NewGuid();
        var rota = $"/api/wl/campo/ordens/{id}/pecas/{peca}/checking";

        factory.Uploads.FailPut = true;
        using (var form = Foto(idCliente))
            (await client.PostAsync(rota, form)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        using (var ctx = new VeiculandoDataContext())
            (await ctx.CheckingFotos.CountAsync(x => x.IdClienteAcao == idCliente)).Should().Be(0);

        factory.Uploads.FailPut = false;
        using (var form = Foto(idCliente))
            (await client.PostAsync(rota, form)).StatusCode.Should().Be(HttpStatusCode.OK);
        factory.Uploads.Files.Should().ContainSingle();
    }
}
