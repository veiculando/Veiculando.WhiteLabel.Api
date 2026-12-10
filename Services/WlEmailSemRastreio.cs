using SendGrid.Helpers.Mail;

namespace Veiculando.WhiteLabel.Api.Services;

/// <summary>
/// E-mails de senha e de código de confirmação saem sem rastreamento do SendGrid.
/// </summary>
/// <remarks>
/// Com o rastreamento de clique ligado na conta, o SendGrid troca o link do e-mail
/// por um redirecionador próprio em http (url5744.veiculando.com.br/ls/click…):
/// o token de senha passa por um terceiro e o primeiro salto sai sem TLS. O pixel
/// de abertura não serve para nada num e-mail transacional. Achado no teste do
/// VEI-RD-181 (09/12/2026).
/// </remarks>
public static class WlEmailSemRastreio
{
    public static SendGridMessage Aplicar(SendGridMessage mensagem)
    {
        mensagem.SetClickTracking(false, false);
        mensagem.SetOpenTracking(false);
        return mensagem;
    }
}
