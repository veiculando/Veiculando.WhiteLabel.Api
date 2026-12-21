using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Middleware;

namespace Veiculando.WhiteLabel.Api.Services;

public sealed record CheckingFotoApp(int Id, DateTime EnviadaEm);

public sealed record CheckingPecaApp(int IdPedidoItem, string Codigo, string Suporte, string Endereco, string Bairro,
    string Cidade, string Pedido, DateTime Inicio, DateTime Fim, IReadOnlyList<CheckingFotoApp> Fotos)
{
    public bool Comprovada => Fotos.Count > 0;
}

public sealed record CheckingCampanhaApp(string Marca, string CampanhaCodigo, string CampanhaNome, string Anunciante,
    IReadOnlyList<CheckingPecaApp> Pecas)
{
    public int Comprovadas => Pecas.Count(p => p.Comprovada);
}

/// <summary>
/// VEI-RD-199: checking da campanha para o App (aba Checking). Só os itens desta exibidora e só as
/// fotos que ela aprovou: o anunciante vê a comprovação, não a triagem. O relatório de checking do
/// FileServer não serve aqui porque junta todas as exibidoras da campanha e não tem autenticação.
/// </summary>
public sealed class CheckingApp
{
    public const int MaximoFotosPdf = 400;

    private readonly VeiculandoDataContext _db;
    private readonly ITenantQueries _tenant;
    private readonly IWlUploadStorage _storage;
    private readonly IWlArquivoLegado _arquivoLegado;
    private readonly IWlTenantResolver _tenantResolver;
    private readonly ILogger<CheckingApp> _logger;

    public CheckingApp(VeiculandoDataContext db, ITenantQueries tenant, IWlUploadStorage storage, IWlArquivoLegado arquivoLegado,
        IWlTenantResolver tenantResolver, ILogger<CheckingApp> logger)
    {
        _db = db;
        _tenant = tenant;
        _storage = storage;
        _arquivoLegado = arquivoLegado;
        _tenantResolver = tenantResolver;
        _logger = logger;
    }

    /// <summary>Itens de checking desta exibidora na campanha, por cidade e endereço.</summary>
    public async Task<CheckingCampanhaApp> MontarAsync(int idCampanha, CancellationToken ct)
    {
        var afiliada = _tenant.AfiliadaId;
        var itens = await _db.CheckingItens.AsNoTracking()
            .Where(i => i.PedidoInsercaoItem.PedidoInsercao.IdAfiliada == afiliada
                && i.PedidoInsercaoItem.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo
                && i.PedidoInsercaoItem.PedidoItem.Pedido.IdCampanha == idCampanha
                && i.PedidoInsercaoItem.PedidoItem.Status != StatusPedidoItemEnum.Deletado)
            .Select(i => new
            {
                i.IdPedidoItem,
                Codigo = i.Peca.Codigo,
                Suporte = i.Peca.Suporte.Nome,
                i.Peca.Local.Endereco.Logradouro,
                i.Peca.Local.Endereco.Numero,
                i.Peca.Local.Endereco.Complemento,
                i.Peca.Local.Endereco.Bairro,
                Cidade = i.Peca.Local.Cidade.Nome,
                Uf = i.Peca.Local.Cidade.Estado.Sigla,
                Pedido = i.PedidoInsercaoItem.PedidoItem.Pedido.Codigo,
                Inicio = i.PedidoInsercaoItem.PedidoItem.Pedido.Periodo.DataInicio,
                Fim = i.PedidoInsercaoItem.PedidoItem.Pedido.Periodo.DataFim,
                Fotos = i.Fotos.Where(f => f.Status == StatusCheckingItemEnum.Aprovado && f.StatusExibicao != StatusExibicaoEnum.Deletado)
                    .OrderBy(f => f.Ordem).ThenBy(f => f.DataCadastro)
                    .Select(f => new { f.Id, f.DataCadastro })
            })
            .ToListAsync(ct);

        var pecas = itens
            .Select(i => new CheckingPecaApp(i.IdPedidoItem, i.Codigo, Limpo(i.Suporte),
                Controllers.PedidosReservaController.MontarEndereco(i.Logradouro, i.Numero, i.Complemento),
                Limpo(i.Bairro), i.Cidade == null ? null : $"{i.Cidade.Trim()}/{i.Uf}", i.Pedido, i.Inicio, i.Fim,
                i.Fotos.Select(f => new CheckingFotoApp(f.Id, DateTime.SpecifyKind(f.DataCadastro, DateTimeKind.Utc))).ToList()))
            .OrderBy(p => p.Cidade).ThenBy(p => p.Endereco).ThenBy(p => p.Inicio)
            .ToList();

        var campanha = await _db.Campanhas.AsNoTracking().Where(c => c.Id == idCampanha)
            .Select(c => new { c.Codigo, c.Nome, Cliente = c.Cliente.Nome }).SingleAsync(ct);
        var marca = (await _tenantResolver.ObterBrandingAsync(afiliada))?.NomeExibicao ?? "Veiculando";
        return new CheckingCampanhaApp(marca, campanha.Codigo, Limpo(campanha.Nome), Limpo(campanha.Cliente), pecas);
    }

    /// <summary>Foto aprovada de um item de checking desta exibidora nesta campanha; null fora disso.</summary>
    public async Task<CampoImagem> FotoAsync(int idCampanha, int fotoId, CancellationToken ct)
    {
        var afiliada = _tenant.AfiliadaId;
        var foto = await _db.CheckingFotos.AsNoTracking()
            .Where(f => f.Id == fotoId && f.Status == StatusCheckingItemEnum.Aprovado && f.StatusExibicao != StatusExibicaoEnum.Deletado
                && f.CheckingItem.PedidoInsercaoItem.PedidoInsercao.IdAfiliada == afiliada
                && f.CheckingItem.PedidoInsercaoItem.PedidoInsercao.StatusExibicao == StatusExibicaoEnum.Ativo
                && f.CheckingItem.PedidoInsercaoItem.PedidoItem.Pedido.IdCampanha == idCampanha)
            .Select(f => new { f.IdPedidoItem, f.UrlArquivo })
            .SingleOrDefaultAsync(ct);
        return foto == null ? null : await LerAsync(foto.IdPedidoItem, foto.UrlArquivo, ct);
    }

    /// <summary>Mesmas regras do download da exibidora (UploadsController.BaixarChecking).</summary>
    private async Task<CampoImagem> LerAsync(int idPedidoItem, string urlArquivo, CancellationToken ct)
    {
        var caminho = CampoImagemCaminho.Checking(urlArquivo);
        if (caminho == null) return null;
        if (caminho.Value.Legado != null) return await _arquivoLegado.AbrirAsync(caminho.Value.Legado, ct);
        var key = caminho.Value.ChaveWl;
        try
        {
            var parsed = WlUploadKey.Parse(key);
            if (parsed.TenantId != _tenant.AfiliadaId || parsed.Kind != "checking" || parsed.ResourceId != idPedidoItem) return null;
        }
        catch (ArgumentException) { return null; }
        var info = await _storage.InfoAsync(key, ct);
        return new CampoImagem(await _storage.ReadAsync(key, ct), info.ContentType);
    }

    public static string NomeArquivo(CheckingCampanhaApp c) => $"Checking-{c.CampanhaCodigo}.pdf";

    /// <summary>Relatório de checking: cada peça com as fotos aprovadas. Foto que falhar vira "Foto indisponível".</summary>
    public async Task<byte[]> GerarPdfAsync(int idCampanha, CheckingCampanhaApp c, CancellationToken ct)
    {
        var fotos = new Dictionary<int, byte[]>();
        foreach (var f in c.Pecas.SelectMany(p => p.Fotos).Take(MaximoFotosPdf))
        {
            try
            {
                var imagem = await FotoAsync(idCampanha, f.Id, ct);
                if (imagem == null) continue;
                await using var conteudo = imagem.Conteudo;
                using var copia = new MemoryStream();
                await conteudo.CopyToAsync(copia, ct);
                // Só a miniatura fica na memória: são até 400 fotos, e a de celular passa de 3 MB.
                var miniatura = Miniatura(copia.ToArray());
                if (miniatura != null) fotos[f.Id] = miniatura;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Foto de checking {FotoId} indisponível para o PDF.", f.Id);
            }
        }
        return GerarPdf(c, fotos);
    }

    /// <summary>
    /// Foto no tamanho da moldura do PDF (120 x 90 pt, perto de 290 dpi), recortada como o
    /// <see cref="ResumoSimulacao.DesenharFoto"/> faria. Null se não for imagem ou passar do teto de pixels.
    /// </summary>
    public static byte[] Miniatura(byte[] original)
    {
        try
        {
            var info = Image.Identify(original);
            if (info == null || (long)info.Width * info.Height > FotoPecaImagem.PixelsMaximos) return null;
            using var imagem = Image.Load<Rgba32>(original);
            imagem.Mutate(x => x.AutoOrient().BackgroundColor(Color.White)
                .Resize(new ResizeOptions { Mode = ResizeMode.Crop, Size = new Size(480, 360) }));
            imagem.Metadata.ExifProfile = null;
            using var saida = new MemoryStream();
            imagem.SaveAsJpeg(saida, new JpegEncoder { Quality = 80 });
            return saida.ToArray();
        }
        catch (Exception ex) when (ex is ImageFormatException or ImageProcessingException or NotSupportedException) { return null; }
    }

    public static byte[] GerarPdf(CheckingCampanhaApp c, IReadOnlyDictionary<int, byte[]> fotos)
    {
        using var document = new PdfDocument();
        document.Info.Title = $"Checking {c.CampanhaCodigo}";
        PdfPage page = null;
        XGraphics gfx = null;
        var fTitulo = new XFont("Arial", 15, XFontStyle.Bold);
        var fSub = new XFont("Arial", 9, XFontStyle.Regular);
        var fNegrito = new XFont("Arial", 9, XFontStyle.Bold);
        var fTexto = new XFont("Arial", 8.5, XFontStyle.Regular);
        var linha = new XPen(XColors.LightGray, 0.5);
        const double margem = 36, fotoL = 120, fotoA = 90, espaco = 8;
        double y = 0;
        double Util() => page.Width.Point - margem * 2;

        void Texto(string t, XFont f, XBrush b, double x, double largura) =>
            gfx.DrawString(ResumoSimulacao.Cortar(gfx, t ?? "—", f, largura), f, b, new XRect(x, y, largura, f.Size + 4), XStringFormats.TopLeft);

        void NovaPagina()
        {
            page = document.AddPage();
            page.Size = PdfSharpCore.PageSize.A4;
            gfx?.Dispose();
            gfx = XGraphics.FromPdfPage(page);
            y = margem;
            Texto($"{c.Marca} · Relatório de checking", fTitulo, XBrushes.Black, margem, Util());
            y += 22;
            Texto($"{c.CampanhaNome ?? c.CampanhaCodigo} ({c.CampanhaCodigo})" + (c.Anunciante == null ? "" : $" · {c.Anunciante}"), fSub, XBrushes.Gray, margem, Util());
            y += 14;
            Texto($"{c.Comprovadas} de {c.Pecas.Count} peça(s) com comprovação · Gerado em {DateTime.UtcNow.AddHours(-3):dd/MM/yyyy HH:mm}", fSub, XBrushes.Gray, margem, Util());
            y += 22;
        }

        void Garantir(double altura) { if (y + altura > page.Height.Point - margem) NovaPagina(); }

        NovaPagina();
        var porLinha = Math.Max(1, (int)((Util() + espaco) / (fotoL + espaco)));
        foreach (var p in c.Pecas)
        {
            Garantir(40 + (p.Comprovada ? fotoA + espaco : 0));
            Texto(p.Endereco ?? "Endereço não cadastrado", fNegrito, XBrushes.Black, margem, Util());
            y += 13;
            Texto(string.Join(" · ", new[] { p.Bairro, p.Cidade, p.Suporte, p.Codigo, $"{p.Inicio:dd/MM} a {p.Fim:dd/MM/yyyy}" }.Where(s => s != null)),
                fTexto, XBrushes.DimGray, margem, Util());
            y += 14;
            if (!p.Comprovada)
            {
                Texto("Comprovação ainda não publicada pela exibidora.", fTexto, XBrushes.Gray, margem, Util());
                y += 16;
            }
            for (var i = 0; i < p.Fotos.Count; i += porLinha)
            {
                Garantir(fotoA + espaco);
                var x = margem;
                foreach (var f in p.Fotos.Skip(i).Take(porLinha))
                {
                    if (!fotos.TryGetValue(f.Id, out var bytes) || !ResumoSimulacao.DesenharFoto(gfx, bytes, x, y, fotoL, fotoA))
                    {
                        gfx.DrawRectangle(linha, XBrushes.WhiteSmoke, x, y, fotoL, fotoA);
                        gfx.DrawString("Foto indisponível", fTexto, XBrushes.Gray, new XRect(x, y, fotoL, fotoA), XStringFormats.Center);
                    }
                    x += fotoL + espaco;
                }
                y += fotoA + espaco;
            }
            gfx.DrawLine(linha, margem, y, margem + Util(), y);
            y += 10;
        }
        if (c.Pecas.Count == 0) Texto("Nenhuma peça desta campanha tem checking ainda.", fTexto, XBrushes.Gray, margem, Util());

        gfx.Dispose();
        using var saida = new MemoryStream();
        document.Save(saida, false);
        return saida.ToArray();
    }

    private static string Limpo(string valor) => string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
}
