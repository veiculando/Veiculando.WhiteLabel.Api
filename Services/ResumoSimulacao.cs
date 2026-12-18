using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Storage;
using Microsoft.Extensions.Logging;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Middleware;

namespace Veiculando.WhiteLabel.Api.Services;

public sealed record ResumoItem(string Codigo, string Suporte, string Endereco, string Bairro, string Cidade, decimal Valor, byte[] Foto);

public sealed record ResumoPedido(string Codigo, string Cidade, string Periodo, DateTime Inicio, DateTime Fim, IReadOnlyList<ResumoItem> Itens)
{
    public decimal Total => Itens.Sum(i => i.Valor);
}

public sealed record Resumo(string Marca, string CampanhaCodigo, string CampanhaNome, string Anunciante, IReadOnlyList<ResumoPedido> Pedidos)
{
    public decimal Total => Pedidos.Sum(p => p.Total);
}

/// <summary>
/// VEI-SUP-84: resumo da simulação (pontos, fotos e valores) em PDF, para baixar no App
/// e para seguir anexo no e-mail depois de salvar a simulação.
/// </summary>
public sealed class ResumoSimulacao
{
    public const int MaximoPedidos = 20;
    private static readonly CultureInfo PtBr = new("pt-BR");
    private static readonly Regex FotoWl = new(@"^wl-[a-f0-9]{32}\.(jpg|png)$", RegexOptions.CultureInvariant);

    private readonly VeiculandoDataContext _db;
    private readonly ITenantQueries _tenant;
    private readonly IWlUploadStorage _storage;
    private readonly IFotoPecaFileServer _fotoFileServer;
    private readonly IWlTenantResolver _tenantResolver;
    private readonly ILogger<ResumoSimulacao> _logger;

    public ResumoSimulacao(VeiculandoDataContext db, ITenantQueries tenant, IWlUploadStorage storage,
        IFotoPecaFileServer fotoFileServer, IWlTenantResolver tenantResolver, ILogger<ResumoSimulacao> logger)
    {
        _db = db;
        _tenant = tenant;
        _storage = storage;
        _fotoFileServer = fotoFileServer;
        _tenantResolver = tenantResolver;
        _logger = logger;
    }

    /// <summary>Pedidos da campanha desta exibidora; null quando nenhum dos códigos é dela.</summary>
    public async Task<Resumo> MontarAsync(int idCampanha, IReadOnlyCollection<string> codigosPedidos, CancellationToken ct)
    {
        var codigos = codigosPedidos.ToArray();
        var itens = await _db.PedidoItens.AsNoTracking()
            .Where(AppCampanhasEscopo.ItemDaExibidora(_tenant.AfiliadaId))
            .Where(i => i.Pedido.IdCampanha == idCampanha && codigos.Contains(i.Pedido.Codigo) &&
                i.Pedido.Status != StatusPedidoEnum.Cancelado && i.Pedido.Status != StatusPedidoEnum.Revisado)
            .Include(i => i.Pedido.Campanha.Cliente)
            .Include(i => i.Pedido.Periodo)
            .Include(i => i.Peca.Suporte)
            .Include(i => i.Peca.Local.Cidade.Estado)
            .ToListAsync(ct);
        if (itens.Count == 0) return null;

        var fotos = new Dictionary<int, byte[]>();
        foreach (var peca in itens.Select(i => i.Peca).GroupBy(p => p.Id).Select(g => g.First()))
            fotos[peca.Id] = await FotoAsync(peca, ct);

        var campanha = itens[0].Pedido.Campanha;
        var pedidos = itens.GroupBy(i => i.Pedido.Codigo)
            .Select(g =>
            {
                var pedido = g.First().Pedido;
                var lista = g.OrderBy(i => i.Peca.Local?.Endereco?.Logradouro).ThenBy(i => i.Peca.Codigo)
                    .Select(i => new ResumoItem(
                        i.Peca.Codigo,
                        Limpo(i.Peca.Suporte?.Nome),
                        Controllers.PedidosReservaController.MontarEndereco(i.Peca.Local?.Endereco?.Logradouro, i.Peca.Local?.Endereco?.Numero, i.Peca.Local?.Endereco?.Complemento),
                        Limpo(i.Peca.Local?.Endereco?.Bairro),
                        Cidade(i.Peca.Local?.Cidade),
                        i.ValorBruto,
                        fotos[i.Peca.Id]))
                    .ToList();
                return new ResumoPedido(pedido.Codigo, Cidade(g.First().Peca.Local?.Cidade), pedido.Periodo?.Codigo,
                    pedido.Periodo?.DataInicio ?? default, pedido.Periodo?.DataFim ?? default, lista);
            })
            .OrderBy(p => p.Inicio).ThenBy(p => p.Cidade).ToList();

        var marca = (await _tenantResolver.ObterBrandingAsync(_tenant.AfiliadaId))?.NomeExibicao ?? "Veiculando";
        return new Resumo(marca, campanha.Codigo, Limpo(campanha.Nome), Limpo(campanha.Cliente?.Nome), pedidos);
    }

    /// <summary>Foto da peça (upload do WL ou FileServer do Core). Sem foto ou com erro, o PDF segue sem ela.</summary>
    private async Task<byte[]> FotoAsync(Peca peca, CancellationToken ct)
    {
        var nome = peca.Foto?.ArquivoNome;
        if (string.IsNullOrWhiteSpace(nome)) return null;
        try
        {
            if (FotoWl.IsMatch(nome))
            {
                var key = $"tenant-{_tenant.AfiliadaId}/pecas/{peca.Id}/{nome}";
                var info = await _storage.InfoAsync(key, ct);
                if (info.ContentType != "image/jpeg" && info.ContentType != "image/png") return null;
                await using var stream = await _storage.ReadAsync(key, ct);
                using var memoria = new MemoryStream();
                await stream.CopyToAsync(memoria, ct);
                return memoria.ToArray();
            }
            if (!FileServerFotoPeca.NomeValido(nome)) return null;
            return (await _fotoFileServer.ObterAsync(nome, ct))?.Conteudo;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or StorageException or IOException or System.Net.Http.HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "WL_RESUMO_FOTO_FALHOU tenant={Tenant} peca={Codigo}", _tenant.AfiliadaId, peca.Codigo);
            return null;
        }
    }

    private static string Limpo(string valor) => string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();

    private static string Cidade(Cidade cidade) =>
        cidade == null ? null : Limpo(cidade.Estado == null ? cidade.Nome : $"{cidade.Nome?.Trim()} - {cidade.Estado.Sigla?.Trim()}");

    public static string NomeArquivo(Resumo r) => $"Simulacao-{r.CampanhaCodigo}.pdf";

    public static byte[] GerarPdf(Resumo r)
    {
        using var document = new PdfDocument();
        document.Info.Title = $"Simulação {r.CampanhaCodigo}";
        PdfPage page = null;
        XGraphics gfx = null;

        var fTitulo = new XFont("Arial", 15, XFontStyle.Bold);
        var fSub = new XFont("Arial", 9, XFontStyle.Regular);
        var fSecao = new XFont("Arial", 11, XFontStyle.Bold);
        var fNegrito = new XFont("Arial", 9, XFontStyle.Bold);
        var fTexto = new XFont("Arial", 8.5, XFontStyle.Regular);
        var linha = new XPen(XColors.LightGray, 0.5);
        const double margem = 36, fotoL = 120, fotoA = 80, bloco = fotoA + 12;
        double y = 0;
        double Util() => page.Width.Point - margem * 2;

        void Texto(string t, XFont f, XBrush b, double x, double largura, XStringFormat formato = null) =>
            gfx.DrawString(Cortar(gfx, t ?? "—", f, largura), f, b, new XRect(x, y, largura, f.Size + 4), formato ?? XStringFormats.TopLeft);

        void NovaPagina()
        {
            page = document.AddPage();
            page.Size = PdfSharpCore.PageSize.A4;
            gfx?.Dispose();
            gfx = XGraphics.FromPdfPage(page);
            y = margem;
            Texto($"{r.Marca} · Resumo da simulação", fTitulo, XBrushes.Black, margem, Util());
            y += 22;
            Texto($"{r.CampanhaNome ?? r.CampanhaCodigo} ({r.CampanhaCodigo})" + (r.Anunciante == null ? "" : $" · {r.Anunciante}"),
                fSub, XBrushes.Gray, margem, Util());
            y += 14;
            Texto($"Gerado em {DateTime.UtcNow.AddHours(-3):dd/MM/yyyy HH:mm}", fSub, XBrushes.Gray, margem, Util());
            y += 20;
        }

        void Garantir(double altura) { if (y + altura > page.Height.Point - margem) NovaPagina(); }

        NovaPagina();
        foreach (var p in r.Pedidos)
        {
            Garantir(24 + bloco);
            Texto($"{p.Cidade ?? "—"} · {p.Inicio:dd/MM/yyyy} a {p.Fim:dd/MM/yyyy}" + (p.Periodo == null ? "" : $" ({p.Periodo})"),
                fSecao, XBrushes.Black, margem, Util() - 140);
            Texto($"Simulação {p.Codigo}", fSub, XBrushes.Gray, margem + Util() - 140, 140, XStringFormats.TopRight);
            y += 18;
            gfx.DrawLine(linha, margem, y, margem + Util(), y);
            y += 6;

            foreach (var i in p.Itens)
            {
                Garantir(bloco);
                var topo = y;
                if (!DesenharFoto(gfx, i.Foto, margem, topo, fotoL, fotoA))
                {
                    gfx.DrawRectangle(linha, XBrushes.WhiteSmoke, margem, topo, fotoL, fotoA);
                    gfx.DrawString("Sem foto", fTexto, XBrushes.Gray, new XRect(margem, topo, fotoL, fotoA), XStringFormats.Center);
                }
                var x = margem + fotoL + 12;
                var largura = Util() - fotoL - 12 - 110;
                Texto(i.Endereco ?? "Endereço não cadastrado", fNegrito, XBrushes.Black, x, largura);
                y += 14;
                var local = string.Join(" · ", new[] { i.Bairro, i.Cidade }.Where(s => s != null));
                if (local.Length > 0) { Texto(local, fTexto, XBrushes.DimGray, x, largura); y += 12; }
                Texto(string.Join(" · ", new[] { i.Suporte, i.Codigo }.Where(s => s != null)), fTexto, XBrushes.DimGray, x, largura);
                y = topo;
                Texto(i.Valor.ToString("C", PtBr), fNegrito, XBrushes.Black, margem + Util() - 110, 110, XStringFormats.TopRight);
                y = topo + bloco;
            }

            Garantir(20);
            Texto($"{p.Itens.Count} ponto(s) · Subtotal {p.Total.ToString("C", PtBr)}", fNegrito, XBrushes.Black, margem, Util(), XStringFormats.TopRight);
            y += 24;
        }

        Garantir(48);
        gfx.DrawLine(new XPen(XColors.Black, 0.8), margem, y, margem + Util(), y);
        y += 8;
        Texto($"Total da simulação: {r.Total.ToString("C", PtBr)}", fSecao, XBrushes.Black, margem, Util(), XStringFormats.TopRight);
        y += 22;
        Texto("Simulação não é reserva: as peças não ficam bloqueadas. Preço e disponibilidade são confirmados ao fechar o pedido.",
            fTexto, XBrushes.Gray, margem, Util());

        gfx.Dispose();
        using var saida = new MemoryStream();
        document.Save(saida, false);
        return saida.ToArray();
    }

    internal static bool DesenharFoto(XGraphics gfx, byte[] foto, double x, double y, double largura, double altura)
    {
        if (foto == null || foto.Length == 0) return false;
        try
        {
            using var imagem = XImage.FromStream(() => new MemoryStream(foto));
            // Preenche a moldura sem distorcer: escala pelo lado que sobra e recorta o excesso.
            var escala = Math.Max(largura / imagem.PointWidth, altura / imagem.PointHeight);
            var w = imagem.PointWidth * escala;
            var h = imagem.PointHeight * escala;
            gfx.Save();
            gfx.IntersectClip(new XRect(x, y, largura, altura));
            gfx.DrawImage(imagem, x - (w - largura) / 2, y - (h - altura) / 2, w, h);
            gfx.Restore();
            return true;
        }
        catch (Exception)
        {
            return false; // arquivo corrompido ou formato não suportado: segue sem foto
        }
    }

    internal static string Cortar(XGraphics gfx, string texto, XFont fonte, double largura)
    {
        if (gfx.MeasureString(texto, fonte).Width <= largura) return texto;
        while (texto.Length > 1 && gfx.MeasureString(texto + "…", fonte).Width > largura) texto = texto[..^1];
        return texto + "…";
    }
}
