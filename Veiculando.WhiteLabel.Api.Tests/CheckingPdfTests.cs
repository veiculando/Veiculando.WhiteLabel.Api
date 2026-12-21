using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FluentAssertions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Veiculando.WhiteLabel.Api.Services;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>VEI-RD-199: o PDF de checking guarda só a miniatura de cada foto.</summary>
public class CheckingPdfTests
{
    private static byte[] Foto(bool png)
    {
        using var img = new Image<Rgba32>(3000, 2000, new Rgba32(200, 30, 30));
        using var ms = new MemoryStream();
        if (png) img.SaveAsPng(ms); else img.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Miniatura_tem_o_tamanho_da_moldura_e_entra_no_pdf(bool png)
    {
        var miniatura = CheckingApp.Miniatura(Foto(png));

        var info = Image.Identify(miniatura);
        (info.Width, info.Height).Should().Be((480, 360));

        var peca = new CheckingPecaApp(1, "P-1", "Outdoor", "Av. Brasil, 10", "Centro", "Goiânia/GO", "PED-1",
            new DateTime(2026, 12, 28), new DateTime(2027, 1, 10), new[] { new CheckingFotoApp(7, DateTime.UtcNow) });
        var pdf = CheckingApp.GerarPdf(new CheckingCampanhaApp("Aurum", "C-1", "Campanha", "Cliente", new[] { peca }),
            new Dictionary<int, byte[]> { [7] = miniatura });
        Encoding.Latin1.GetString(pdf).Should().StartWith("%PDF-").And.Contain("/Subtype /Image");
    }

    [Fact]
    public void Arquivo_que_nao_e_imagem_fica_sem_miniatura() =>
        CheckingApp.Miniatura(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 1 }).Should().BeNull();
}
