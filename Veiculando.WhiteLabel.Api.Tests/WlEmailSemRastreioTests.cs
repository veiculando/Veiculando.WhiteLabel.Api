using System.Text.Json;
using FluentAssertions;
using SendGrid.Helpers.Mail;
using Veiculando.WhiteLabel.Api.Services;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

// O link de senha não pode passar pelo redirecionador http do SendGrid (VEI-RD-181).
public class WlEmailSemRastreioTests
{
    [Fact]
    public void Mensagem_sai_com_rastreamento_de_clique_e_de_abertura_desligados()
    {
        var mensagem = WlEmailSemRastreio.Aplicar(MailHelper.CreateSingleEmail(
            new EmailAddress("remetente@exemplo.com"), new EmailAddress("destino@exemplo.com"),
            "Assunto", "https://app.exemplo.com/redefinir?token=abc", "<a href=\"https://app.exemplo.com/redefinir?token=abc\">x</a>"));

        var tracking = JsonDocument.Parse(mensagem.Serialize()).RootElement.GetProperty("tracking_settings");
        tracking.GetProperty("click_tracking").GetProperty("enable").GetBoolean().Should().BeFalse();
        tracking.GetProperty("click_tracking").GetProperty("enable_text").GetBoolean().Should().BeFalse();
        tracking.GetProperty("open_tracking").GetProperty("enable").GetBoolean().Should().BeFalse();
    }
}
