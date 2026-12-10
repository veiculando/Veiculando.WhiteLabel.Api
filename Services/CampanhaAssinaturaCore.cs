using System;
using System.Linq;
using System.Reflection;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Enums;

namespace Veiculando.WhiteLabel.Api.Services;

/// <summary>
/// Status da campanha na aprovação do pedido pelo App (VEI-SUP-60): todos os pedidos
/// ativos aprovados → campanha Autorizada.
/// </summary>
/// <remarks>
/// <para>VEI-SUP-76: o <c>Campanha.AtualizaStatusAssinatura</c> do Core exige que <b>todos</b>
/// os pedidos estejam aprovados, inclusive os cancelados e revisados. Em produção a campanha
/// "REDE CASA NOBRE" tinha um pedido cancelado e outro aprovado com PI e ficou em
/// PedidoEmAberto ("rascunho" no App). Aqui valem só os pedidos ativos, o mesmo filtro que o
/// <c>Campanha.AdicionarPedido</c> do Core já usa.</para>
/// <para>Reflexão pelo mesmo motivo do <see cref="CampanhaEdicaoCore"/>: o setter de
/// <c>Status</c> e o <c>RegistrarAlteracao</c> não são públicos no Core fixado em core.ref.
/// Se a assinatura mudar num bump do core.ref, o tipo falha ao carregar e o teste de aprovação
/// quebra no CI.</para>
/// </remarks>
public static class CampanhaAssinaturaCore
{
    private static readonly PropertyInfo StatusProp = typeof(Campanha).GetProperty(nameof(Campanha.Status))
        ?? throw new MissingMemberException("Campanha.Status não existe no Core fixado em core.ref.");

    private static readonly MethodInfo Registrar = typeof(Campanha).GetMethod("RegistrarAlteracao",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, binder: null,
            Type.EmptyTypes, modifiers: null)
        ?? throw new MissingMethodException("Campanha.RegistrarAlteracao() não existe no Core fixado em core.ref.");

    public static void AtualizarStatus(Campanha campanha)
    {
        var ativos = campanha.Pedidos
            .Where(p => p.Status != StatusPedidoEnum.Cancelado && p.Status != StatusPedidoEnum.Revisado)
            .ToList();
        if (ativos.Count > 0 && ativos.All(p => p.Status == StatusPedidoEnum.Aprovado))
            StatusProp.SetValue(campanha, StatusCampanhaEnum.Autorizada);

        try
        {
            Registrar.Invoke(campanha, null);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}
