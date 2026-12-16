using System;
using System.IO;
using System.Text;
using FluentAssertions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Veiculando.WhiteLabel.Api.Services;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests
{
    /// <summary>VEI-SUP-84: o PDF do resumo leva a foto de cada ponto.</summary>
    public class ResumoSimulacaoPdfTests
    {
        private static byte[] Imagem(bool png)
        {
            using var img = new Image<Rgba32>(64, 40, new Rgba32(200, 30, 30));
            using var ms = new MemoryStream();
            if (png) img.SaveAsPng(ms); else img.SaveAsJpeg(ms);
            return ms.ToArray();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Pdf_inclui_a_foto_do_ponto(bool png)
        {
            var resumo = new Resumo("Aurum", "C-1", "Campanha", "Cliente", new[]
            {
                new ResumoPedido("C-1-A", "Goiânia - GO", "B-02-2027", new DateTime(2026, 12, 28), new DateTime(2027, 1, 10), new[]
                {
                    new ResumoItem("P-1", "Outdoor", "Av. Brasil, 1500", "Centro", "Goiânia - GO", 1234.5m, Imagem(png)),
                    new ResumoItem("P-2", null, null, null, null, 10m, null),
                    new ResumoItem("P-3", null, "Rua corrompida", null, null, 10m, new byte[] { 1, 2, 3 }),
                })
            });

            var pdf = ResumoSimulacao.GerarPdf(resumo);

            var texto = Encoding.Latin1.GetString(pdf);
            texto.Should().StartWith("%PDF-");
            texto.Should().Contain("/Subtype /Image", "a foto válida entra no PDF; sem foto ou corrompida segue sem");
        }
    }
}
