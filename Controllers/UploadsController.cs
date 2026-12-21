using Veiculando.Shared.Uploads;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Enums;
using Veiculando.Domain.ValueObjects;
using Veiculando.WhiteLabel.Api.Configurations;
using Veiculando.WhiteLabel.Api.Middleware;
using Veiculando.WhiteLabel.Api.Services;

namespace Veiculando.WhiteLabel.Api.Controllers;

[ApiController]
[Route("api/wl")]
[Authorize]
public sealed class UploadsController : WlCoreProxyControllerBase
{
    private readonly VeiculandoDataContext _db;
    private readonly ITenantQueries _tenant;
    private readonly IFileValidationService _validation;
    private readonly IWlUploadStorage _storage;
    private readonly WlUploadPipeline _pipeline;
    private readonly WlUploadReferences _references;
    private readonly ISeedAccountResolver _seed;
    private readonly ILogger<UploadsController> _logger;
    private readonly IFotoPecaFileServer _fotoFileServer;
    private readonly FotoPecaTrava _fotoTrava;
    private readonly CheckingFotoLegado _checkingLegado;
    private readonly IWlArquivoLegado _arquivoLegado;

    public UploadsController(VeiculandoDataContext db, ITenantQueries tenant, IFileValidationService validation,
        IWlUploadStorage storage, WlUploadPipeline pipeline, WlUploadReferences references,
        ISeedAccountResolver seed, ILogger<UploadsController> logger, IFotoPecaFileServer fotoFileServer, FotoPecaTrava fotoTrava,
        CheckingFotoLegado checkingLegado, IWlArquivoLegado arquivoLegado)
        => (_db, _tenant, _validation, _storage, _pipeline, _references, _seed, _logger, _fotoFileServer, _fotoTrava, _checkingLegado, _arquivoLegado) =
            (db, tenant, validation, storage, pipeline, references, seed, logger, fotoFileServer, fotoTrava, checkingLegado, arquivoLegado);

    [HttpPost("pecas/locais/{idLocal}/pecas/{pecaId}/foto")]
    [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    [RequestSizeLimit(11 * 1024 * 1024)]
    public async Task<IActionResult> FotoPeca(int idLocal, int pecaId, [FromForm] IFormFile foto, CancellationToken ct)
    {
        var peca = await _tenant.Pecas.Include(p => p.Local).SingleOrDefaultAsync(p => p.Id == pecaId && p.IdLocal == idLocal
            && p.StatusExibicao != StatusExibicaoEnum.Deletado && p.Local.StatusExibicao != StatusExibicaoEnum.Deletado, ct);
        if (peca == null) return NotFound(new { message = "Peça não encontrada neste local." });
        // Uma foto só por peça: grava no FileServer com o nome do Core (`{Codigo}.jpg`
        // em minúsculas), para Core e WL verem a mesma. PNG é convertido para JPG.
        const long limite = 10 * 1024 * 1024 - 1;
        if (!FotoValida(foto, PoliticaUpload.FotoPeca, out _, out var error)) return BadRequest(new { message = error });
        var nome = FileServerFotoPeca.NomeDaPeca(peca.Codigo);
        if (!FileServerFotoPeca.NomeValido(nome))
            return UnprocessableEntity(new { message = "O código desta peça não permite gravar a foto." });
        if (WlUsuarioId is not > 0) return Forbid();
        try
        {
            var original = await LerAteLimite(foto, limite, ct);
            if (original == null) return StatusCode(413, new { message = "Arquivo maior que o limite permitido." });
            if (original.Length != foto.Length || original.Length == 0) return BadRequest(new { message = "Upload incompleto. Selecione o arquivo e tente novamente." });
            var preparada = FotoPecaImagem.Preparar(original);
            if (preparada == null) return BadRequest(new { message = PoliticaUpload.FotoPeca.MensagemFormato });
            if (preparada.Jpg.Length > limite) return StatusCode(413, new { message = "Arquivo maior que o limite permitido." });

            using var trava = await _fotoTrava.AdquirirAsync(peca.Id, ct);
            if (trava == null) return Conflict(new { message = "Outra troca de foto desta peça está em andamento. Tente novamente em instantes." });
            await _db.Entry(peca).ReloadAsync(ct);

            // O FileServer não guarda versões: sem a cópia confirmada, nada é sobrescrito.
            var anterior = await _fotoFileServer.ObterParaCopiaAsync(nome, ct);
            if (anterior != null) await GuardarCopiaAsync(peca.Id, anterior.Conteudo, anterior.ContentType, ct);
            // PNG convertido ou foto reduzida: o original enviado fica no histórico
            // privado, com formato e resolução cheios.
            if (preparada.GuardarOriginal) await GuardarCopiaAsync(peca.Id, original, preparada.ContentTypeOriginal, ct);

            try
            {
                await _fotoFileServer.EnviarAsync(peca.Codigo, preparada.Jpg, ct);
                await GravarFotoAsync(peca, nome, ct);
            }
            catch
            {
                await RestaurarFotoAsync(peca.Codigo, anterior, preparada.Jpg);
                throw;
            }
            var hash = Convert.ToHexString(SHA256.HashData(preparada.Jpg)).ToLowerInvariant();
            return Ok(new { message = "Foto salva. Recarregue a lista para conferir.", fileName = nome, sha256 = hash, size = preparada.Jpg.Length });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "O registro foi alterado por outra operação. Recarregue antes de reenviar." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
    }

    private async Task GuardarCopiaAsync(int pecaId, byte[] conteudo, string contentType, CancellationToken ct)
    {
        var name = "wl-" + Guid.NewGuid().ToString("N") + (contentType == "image/png" ? ".png" : ".jpg");
        var hash = Convert.ToHexString(SHA256.HashData(conteudo)).ToLowerInvariant();
        var file = new WlStoredFile(Key(WlUploadKey.HistoricoPeca, pecaId, name), name, contentType, conteudo.Length, hash, DateTimeOffset.UtcNow);
        using var body = new MemoryStream(conteudo);
        await _storage.PutAsync(file, body, WlUsuarioId.Value, ct);
        try { await _storage.CommitAsync(file.Key, ct); }
        catch (Exception error)
        {
            // O blob já está gravado; o reconciliador conclui a marcação e não apaga cópias.
            _logger.LogWarning(error, "WL_UPLOAD_RECONCILE_PENDING {Key}", file.Key);
        }
    }

    /// <summary>
    /// O arquivo já foi trocado, então um conflito com outra alteração da peça (por
    /// exemplo, um cadastro no Core) não desfaz a troca: recarrega e grava de novo.
    /// </summary>
    private async Task GravarFotoAsync(Peca peca, string nome, CancellationToken ct)
    {
        for (var tentativa = 1; ; tentativa++)
        {
            peca.AlterarFoto(nome);
            peca.RegistrarOrigem(FonteOrigemEnum.WhiteLabel, null, WlUsuarioId);
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (tentativa == 1)
            {
                await _db.Entry(peca).ReloadAsync(ct);
            }
        }
    }

    /// <summary>
    /// Devolve ao FileServer o arquivo substituído quando a troca não se completa, a
    /// menos que outra gravação já o tenha trocado depois desta.
    /// </summary>
    private async Task RestaurarFotoAsync(string codigoPeca, FotoPecaArquivo anterior, byte[] enviada)
    {
        // Sem foto anterior não há o que devolver, e o FileServer não tem rota para apagar.
        if (anterior == null) return;
        // O cliente pode ter desconectado. A restauração tem prazo próprio.
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var nome = FileServerFotoPeca.NomeDaPeca(codigoPeca);
            var atual = await _fotoFileServer.ObterParaCopiaAsync(nome, prazo.Token);
            if (atual != null && atual.Conteudo.AsSpan().SequenceEqual(anterior.Conteudo)) return;
            // Mesmo sem confirmação do envio (timeout), só devolve a anterior se o arquivo
            // atual for o que este pedido mandou: outro conteúdo é troca feita no Core.
            if (atual != null && !atual.Conteudo.AsSpan().SequenceEqual(enviada))
            {
                _logger.LogWarning("WL_FOTO_PECA_RESTORE_SKIPPED tenant={Tenant} peca={Codigo}: arquivo alterado por outra gravação", _tenant.AfiliadaId, codigoPeca);
                return;
            }
            await _fotoFileServer.EnviarAsync(codigoPeca, anterior.Conteudo, prazo.Token);
        }
        catch (Exception error)
        {
            // A cópia continua em `pecas-historico`, de onde a foto pode ser recuperada.
            _logger.LogError(error, "WL_FOTO_PECA_RESTORE_FAILED tenant={Tenant} peca={Codigo}", _tenant.AfiliadaId, codigoPeca);
        }
    }

    private static async Task<byte[]> LerAteLimite(IFormFile foto, long limit, CancellationToken ct)
    {
        using var body = new MemoryStream();
        using var source = foto.OpenReadStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + count > limit) return null;
            await body.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return body.ToArray();
    }

    [HttpPost("checking/enviar-foto/{idItemPI}")]
    [Authorize(Policy = AuthorizationSetup.CheckingGerenciar)]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public Task<IActionResult> FotoChecking(int idItemPI, [FromForm] IFormFile foto, CancellationToken ct) =>
        GravarFotoChecking(idItemPI, foto, null, ct);

    /// <summary>
    /// VEI-SUP-32: foto da galeria pela Exibidora, uma por peça da OS, quando a OS
    /// está sem fiscal. Grava o arquivo e o CheckingFoto da peça (mesmo caminho de
    /// <see cref="FotoChecking"/>) e só então muda o status da OS, na mesma transação.
    /// Antes a OS era concluída sem nenhuma foto gravada.
    /// </summary>
    [HttpPost("ordens-servico/{id:int}/pecas/{idPeca:int}/foto-galeria")]
    [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public async Task<IActionResult> FotoGaleriaOrdem(int id, int idPeca, [FromForm] IFormFile foto, CancellationToken ct)
    {
        var ordem = await _tenant.OrdensServico.AsNoTracking().Include(o => o.Pecas).SingleOrDefaultAsync(o => o.Id == id, ct);
        if (ordem == null) return NotFound(new { message = "Ordem de serviço não encontrada." });
        var recusa = BaixaManual.RecusaFoto(ordem.IdFiscal, ordem.Status.ToString());
        if (recusa != null) return Conflict(new { message = recusa });
        var pecaOrdem = ordem.Pecas.FirstOrDefault(p => p.IdPeca == idPeca);
        if (pecaOrdem == null) return NotFound(new { message = "Esta peça não faz parte da ordem de serviço." });
        if (pecaOrdem.Fotografada) return Conflict(new { message = "Esta peça já tem foto." });

        // Item de PI da peça no período da OS: PecaPeriodoStatus -> PedidoInsercao -> item (igual ao campo).
        var idInsercao = await _tenant.PecaPeriodoStatus.AsNoTracking()
            .Where(p => p.IdPeca == idPeca && p.IdPeriodo == ordem.IdPeriodo && p.IdPedidoInsercao != null
                && p.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo)
            .OrderByDescending(p => p.Id).Select(p => p.IdPedidoInsercao).FirstOrDefaultAsync(ct);
        var idItemPI = idInsercao == null ? null : await _tenant.PedidoInsercaoItens.AsNoTracking()
            .Where(i => i.IdPedidoInsercao == idInsercao && i.PedidoItem.IdPeca == idPeca)
            .Select(i => (int?)i.IdPedidoItem).FirstOrDefaultAsync(ct);
        if (idItemPI == null)
            return Conflict(new { message = "A peça não tem PI ativo no período desta ordem de serviço." });

        string status = null;
        var resultado = await GravarFotoChecking(idItemPI.Value, foto, async () =>
        {
            var atual = await _tenant.OrdensServico.Include(o => o.Pecas).SingleAsync(o => o.Id == id, ct);
            if (!atual.RegistrarFotoGaleria(idPeca, DateTimeOffset.UtcNow))
                throw new DbUpdateConcurrencyException("A ordem de serviço mudou antes da foto ser registrada.");
            status = atual.Status.ToString();
        }, ct);
        return resultado is OkObjectResult ? Ok(new { Status = status }) : resultado;
    }

    private async Task<IActionResult> GravarFotoChecking(int idItemPI, IFormFile foto, Func<Task> antesDeSalvar, CancellationToken ct)
    {
        var item = await _tenant.PedidoInsercaoItens
            .Include(i => i.PedidoItem.Peca.Local)
            .Include(i => i.PedidoInsercao.Pedido)
            .Include(i => i.PedidoInsercao.Pedido.Campanha.Pedidos.Select(p => p.PedidosInsercao))
            .Include(i => i.PedidoInsercao.Itens.Select(x => x.PedidoItem))
            .SingleOrDefaultAsync(i => i.IdPedidoItem == idItemPI && i.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo, ct);
        if (item == null) return NotFound(new { message = "Item de PI não encontrado." });
        if (!FotoValida(foto, PoliticaUpload.Checking, out var extensao, out var error)) return BadRequest(new { message = error });

        UsuarioAfiliada actor;
        try
        {
            var account = _seed.Resolve();
            actor = await _db.UsuariosAfiliada.SingleOrDefaultAsync(u => u.IdAfiliada == _tenant.AfiliadaId
                && u.Email.Endereco == account.Email && u.StatusExibicao == StatusExibicaoEnum.Ativo, ct);
            if (actor == null) throw new InvalidOperationException("Conta de serviço Core ausente no tenant.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "WL_UPLOAD_CORE_ACTOR_UNAVAILABLE tenant={Tenant}", _tenant.AfiliadaId);
            return StatusCode(503, new { message = "A conta de serviço da exibidora não está disponível. Nenhuma foto foi salva." });
        }

        CheckingFoto gravada = null;
        return await ExecutarUpload(foto, extensao, "checking", idItemPI, 15 * 1024 * 1024, async file =>
        {
            using var transaction = _db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable);
            var checking = await _db.Checkings
                .Include(c => c.Itens.Select(i => i.Fotos))
                .Include(c => c.Itens.Select(i => i.Peca.Local))
                .Include(c => c.Itens.Select(i => i.PedidoInsercaoItem.PedidoItem))
                .SingleOrDefaultAsync(c => c.IdPedidoInsercao == item.IdPedidoInsercao, ct);
            if (checking == null)
            {
                checking = new Checking(item.PedidoInsercao, actor);
                _db.Checkings.Add(checking);
            }
            var checkingItem = checking.Itens.SingleOrDefault(i => i.IdPedidoItem == idItemPI)
                ?? new CheckingItem(checking, item, actor);
            var metadata = new Dictionary<string, string>
            {
                ["FonteOrigem"] = "WhiteLabel", ["FonteUsuarioId"] = WlUsuarioId.Value.ToString(),
                ["Sha256"] = file.Sha256, ["ContentType"] = file.ContentType,
                ["CapturaGPS"] = "NaoInformada", ["RecebidoEm"] = file.CreatedAt.ToString("O")
            };
            // Não inventar EXIF/geolocalização: arquivo de disco não comprova posição de captura.
            var evidence = new CheckingFoto(checkingItem, WlUploadReferences.Prefix + file.Key, null,
                checked((int)file.Size), new Geolocalizacao(0, 0), metadata, null, actor);
            checkingItem.RegistrarFoto(evidence);
            if (antesDeSalvar != null) await antesDeSalvar();
            await _db.SaveChangesAsync(ct);
            transaction.Commit();
            gravada = evidence;
        }, ct,
        // VEI-RD-171j: copia para o FileServer legado, para as telas de checking do Core.
        (file, bytes) => _checkingLegado.CopiarAsync(gravada.Id, idItemPI, gravada.UrlArquivo, bytes, file.ContentType, ct));
    }

    [HttpGet("pecas/locais/{idLocal}/pecas/{pecaId}/fotos")]
    [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
    public async Task<IActionResult> FotosPeca(int idLocal, int pecaId, CancellationToken ct)
    {
        var peca = await _tenant.Pecas.AsNoTracking().SingleOrDefaultAsync(p => p.Id == pecaId && p.IdLocal == idLocal
            && p.StatusExibicao != StatusExibicaoEnum.Deletado && p.Local.StatusExibicao != StatusExibicaoEnum.Deletado, ct);
        if (peca == null) return NotFound(new { message = "Peça não encontrada neste local." });
        var name = peca.Foto?.ArquivoNome;
        var downloadUrl = $"/api/wl/pecas/locais/{idLocal}/pecas/{pecaId}/foto";
        if (string.IsNullOrEmpty(name) || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^wl-[a-f0-9]{32}\.(jpg|png)$"))
        {
            // Foto da peça no FileServer (a mesma do Core), servida pelo BFF. O ramo
            // de baixo só atende nomes `wl-*` de uploads anteriores ao padrão único.
            FotoPecaArquivo arquivo;
            try { arquivo = await _fotoFileServer.ObterAsync(name, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
            if (arquivo == null) return Ok(Array.Empty<object>());
            return Ok(new[] { new { FileName = name, arquivo.ContentType, Size = (long)arquivo.Conteudo.Length,
                Sha256 = (string)null, CreatedAt = (DateTimeOffset?)null, downloadUrl, status = (string)null } });
        }
        var key = Key("pecas", pecaId, name);
        try { return Ok(new[] { Descriptor(await _storage.InfoAsync(key, ct), downloadUrl) }); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
    }

    [HttpGet("checking/item/{idItemPI}/fotos")]
    [Authorize(Policy = AuthorizationSetup.CheckingGerenciar)]
    public async Task<IActionResult> FotosChecking(int idItemPI, CancellationToken ct)
    {
        if (!await _tenant.PedidoInsercaoItens.AnyAsync(i => i.IdPedidoItem == idItemPI && i.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo, ct))
            return NotFound(new { message = "Item de PI não encontrado." });
        var photos = await _db.CheckingFotos.AsNoTracking().Where(f => f.IdPedidoItem == idItemPI
            && f.CheckingItem.PedidoInsercaoItem.PedidoInsercao.IdAfiliada == _tenant.AfiliadaId
            && f.StatusExibicao != StatusExibicaoEnum.Deletado).ToListAsync(ct);
        var result = new List<object>();
        try
        {
            foreach (var photo in photos)
            {
                var caminho = CampoImagemCaminho.Checking(photo.UrlArquivo);
                if (caminho == null) continue;
                var downloadUrl = $"/api/wl/checking/item/{idItemPI}/fotos/{photo.Id}/arquivo";
                // VEI-RD-171j: foto no FileServer legado (copiada pelo WL ou enviada pelo Core).
                if (caminho.Value.Legado != null)
                {
                    result.Add(new { FileName = caminho.Value.Legado.Split('/')[^1], ContentType = CampoImagemCaminho.ContentType(caminho.Value.Legado),
                        Size = (long)photo.TamanhoArquivo, Sha256 = (string)null, CreatedAt = photo.DataCadastro, downloadUrl,
                        status = photo.Status.ToString() });
                    continue;
                }
                var key = caminho.Value.ChaveWl;
                if (!KeyBelongs(key, "checking", idItemPI)) throw new InvalidOperationException("Referência de evidência inconsistente.");
                result.Add(Descriptor(await _storage.InfoAsync(key, ct), downloadUrl, photo.Status.ToString()));
            }
            return Ok(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
    }

    [HttpGet("pecas/locais/{idLocal}/pecas/{pecaId}/foto")]
    [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
    public async Task<IActionResult> BaixarPeca(int idLocal, int pecaId, CancellationToken ct)
    {
        var peca = await _tenant.Pecas.AsNoTracking().SingleOrDefaultAsync(p => p.Id == pecaId && p.IdLocal == idLocal
            && p.StatusExibicao != StatusExibicaoEnum.Deletado && p.Local.StatusExibicao != StatusExibicaoEnum.Deletado, ct);
        if (peca == null || string.IsNullOrEmpty(peca.Foto?.ArquivoNome)) return NotFound();
        var key = Key("pecas", pecaId, peca.Foto.ArquivoNome);
        if (KeyBelongs(key, "pecas", pecaId)) return await Download(key, ct);

        FotoPecaArquivo arquivo;
        try { arquivo = await _fotoFileServer.ObterAsync(peca.Foto.ArquivoNome, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
        if (arquivo == null) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(arquivo.Conteudo, arquivo.ContentType, peca.Foto.ArquivoNome);
    }

    [HttpGet("checking/item/{idItemPI}/fotos/{fotoId}/arquivo")]
    [Authorize(Policy = AuthorizationSetup.CheckingGerenciar)]
    public async Task<IActionResult> BaixarChecking(int idItemPI, int fotoId, CancellationToken ct)
    {
        var photo = await _db.CheckingFotos.AsNoTracking().SingleOrDefaultAsync(f => f.Id == fotoId && f.IdPedidoItem == idItemPI
            && f.CheckingItem.PedidoInsercaoItem.PedidoInsercao.IdAfiliada == _tenant.AfiliadaId
            && f.CheckingItem.PedidoInsercaoItem.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo
            && f.StatusExibicao != StatusExibicaoEnum.Deletado, ct);
        var caminho = CampoImagemCaminho.Checking(photo?.UrlArquivo);
        if (caminho == null) return NotFound();
        if (caminho.Value.Legado != null)
        {
            CampoImagem imagem;
            try { imagem = await _arquivoLegado.AbrirAsync(caminho.Value.Legado, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
            if (imagem == null) return NotFound();
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(imagem.Conteudo, imagem.ContentType, caminho.Value.Legado.Split('/')[^1]);
        }
        var key = caminho.Value.ChaveWl;
        if (!KeyBelongs(key, "checking", idItemPI)) return NotFound();
        return await Download(key, ct);
    }

    private async Task<IActionResult> Download(string key, CancellationToken ct)
    {
        try
        {
            var file = await _storage.InfoAsync(key, ct);
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(await _storage.ReadAsync(key, ct), file.ContentType, file.FileName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
    }

    // VEI-RD-156b: formatos e limite da PoliticaUpload; a extensão vem do conteúdo.
    private bool FotoValida(IFormFile file, RegraUpload regra, out string extensao, out string error) =>
        _validation.Validar(file, regra, out extensao, out error);

    private async Task<IActionResult> ExecutarUpload(IFormFile foto, string extensao, string kind, int id, long limit, Func<WlStoredFile, Task> commit, CancellationToken ct,
        Func<WlStoredFile, byte[], Task> depois = null)
    {
        if (WlUsuarioId is not > 0) return Forbid();
        try
        {
            using var body = new MemoryStream();
            using var source = foto.OpenReadStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (body.Length + count > limit) return StatusCode(413, new { message = "Arquivo maior que o limite permitido." });
                await body.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (body.Length != foto.Length || body.Length == 0) return BadRequest(new { message = "Upload incompleto. Selecione o arquivo e tente novamente." });
            body.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(body, ct)).ToLowerInvariant();
            body.Position = 0;
            var name = "wl-" + Guid.NewGuid().ToString("N") + "." + extensao;
            var file = new WlStoredFile(Key(kind, id, name), name, PoliticaUpload.ContentTypeDe(extensao), body.Length, hash, DateTimeOffset.UtcNow);
            await _pipeline.SaveAsync(file, body, WlUsuarioId.Value, () => commit(file),
                () => _references.ExistsAsync(file.Key, CancellationToken.None), ct);
            if (depois != null) await depois(file, body.ToArray());
            return Ok(new { message = "Foto salva. Recarregue a lista para conferir.", fileName = name, sha256 = hash, size = file.Size });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "O registro foi alterado por outra operação. Recarregue antes de reenviar." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return StorageError(ex); }
    }

    private IActionResult StorageError(Exception error)
    {
        _logger.LogError(error, "WL_UPLOAD_FAILED tenant={Tenant} actor={Actor}", _tenant.AfiliadaId, WlUsuarioId);
        return StatusCode(503, new { message = "Não foi possível confirmar o arquivo. Recarregue a lista antes de tentar novamente." });
    }
    private string Key(string kind, int id, string name) => $"tenant-{_tenant.AfiliadaId}/{kind}/{id}/{name}";
    private bool KeyBelongs(string key, string kind, int id)
    {
        try { var parsed = WlUploadKey.Parse(key); return parsed.TenantId == _tenant.AfiliadaId && parsed.Kind == kind && parsed.ResourceId == id; }
        catch (ArgumentException) { return false; }
    }
    private static object Descriptor(WlStoredFile file, string downloadUrl, string status = null) =>
        new { file.FileName, file.ContentType, file.Size, file.Sha256, file.CreatedAt, downloadUrl, status };
}
