using ChatwootClassifier.Masking;
using ChatwootClassifier.Data;

namespace ChatwootClassifier.Tests;

public class PiiMaskerTests
{
    private static string Mask(string text) => PiiMasker.Mask(text, KnownNames.None);

    [Theory]
    // Phones
    [InlineData("meu cel é 11 99999-8888", "meu cel é [TELEFONE]")]
    [InlineData("liga (11) 99999-8888 por favor", "liga [TELEFONE] por favor")]
    [InlineData("whats +55 11 99999 8888", "whats [TELEFONE]")]
    [InlineData("+55 (21) 3333-4444", "[TELEFONE]")]
    [InlineData("tel 11999998888", "tel [TELEFONE]")]
    [InlineData("fixo 3333-4444", "fixo [TELEFONE]")]
    [InlineData("US +1 415 555 0100", "US [TELEFONE]")]
    // Documents
    [InlineData("CPF 123.456.789-09", "CPF [CPF]")]
    [InlineData("cpf: 123456789-09", "cpf: [CPF]")]
    [InlineData("CNPJ 12.345.678/0001-90", "CNPJ [CNPJ]")]
    [InlineData("cnpj 12345678000190", "cnpj [CNPJ]")]
    [InlineData("RG 12.345.678-X", "RG [RG]")]
    [InlineData("cartão 4111 1111 1111 1111", "cartão [CARTAO]")]
    [InlineData("cartão 4111-1111-1111-1111", "cartão [CARTAO]")]
    // Address, e-mail, URL
    [InlineData("CEP 01310-100", "CEP [CEP]")]
    [InlineData("email maria.silva@empresa.com.br ok", "email [EMAIL] ok")]
    [InlineData("veja https://sistema.com/boleto?id=abc&token=xyz", "veja [URL]")]
    [InlineData("acessa www.exemplo.com.br/login", "acessa [URL]")]
    [InlineData("site empresa.com.br/pedidos", "site [URL]")]
    // Generic long numbers (protocols, accounts, unformatted CEP)
    [InlineData("protocolo 20261127001", "protocolo [NUMERO]")]
    [InlineData("pedido 8812345", "pedido [NUMERO]")]
    [InlineData("cep 01310100", "cep [NUMERO]")]
    public void Masks_personal_data(string input, string expected) =>
        Assert.Equal(expected, Mask(input));

    [Theory]
    [InlineData("O sistema deu erro 500 ao emitir a nota")]
    [InlineData("Paguei R$ 1.500,00 no dia 27/11/2026 às 14:30")]
    [InlineData("Versão 3.2.1 do app, código 1234")]
    [InlineData("Obrigado pelo atendimento!")]
    public void Keeps_text_without_personal_data(string input) =>
        Assert.Equal(input, Mask(input));

    [Fact]
    public void Replaces_known_names_whole_word_ignoring_case_and_accents()
    {
        var names = new KnownNames(Customers: ["João da Silva"], Agents: ["Mariana Souza"]);

        var masked = PiiMasker.Mask("Oi JOAO, aqui é a mariana. Silva, João Silva e Joaozinho", names);

        Assert.Equal("Oi [CLIENTE], aqui é a [AGENTE]. [CLIENTE], [CLIENTE] [CLIENTE] e Joaozinho", masked);
    }

    [Fact]
    public void Customer_wins_when_name_part_is_shared_with_agent()
    {
        var names = new KnownNames(Customers: ["Ana Lima"], Agents: ["Ana Costa"]);

        Assert.Equal("[CLIENTE] [CLIENTE] e [AGENTE]", PiiMasker.Mask("Ana Lima e Costa", names));
    }

    [Fact]
    public void Ignores_short_parts_connectors_and_phone_like_contact_names()
    {
        Assert.Equal(["Maria", "Silva"], PiiMasker.SplitName("Maria de Oliveira da Silva").Where(p => p != "Oliveira").ToArray());
        Assert.Empty(PiiMasker.SplitName("+55 11 99999-8888"));
        Assert.Empty(PiiMasker.SplitName("Jo"));
    }

    [Fact]
    public void Email_containing_a_known_name_is_masked_as_email()
    {
        var names = new KnownNames(Customers: ["Maria"], Agents: []);

        Assert.Equal("[EMAIL]", PiiMasker.Mask("maria@gmail.com", names));
    }

    [Theory]
    [InlineData("meu cel é 11 99999-8888, CPF 123.456.789-09, maria@x.com, https://a.com/b")]
    [InlineData("CNPJ 12.345.678/0001-90 cartão 4111 1111 1111 1111 CEP 01310-100")]
    public void Masked_text_passes_the_detector_and_masking_is_idempotent(string input)
    {
        var names = new KnownNames(["Maria"], []);
        var once = PiiMasker.Mask(input, names);

        Assert.Empty(PiiDetector.Detect(once));
        Assert.Equal(once, PiiMasker.Mask(once, names));
    }

    [Fact]
    public void MaskConversation_uses_contact_and_agent_names_and_skips_already_masked()
    {
        var conversation = new Data.Conversation
        {
            Id = 1,
            ContactName = "Carlos Pereira",
            Messages =
            [
                // sender_type left empty on purpose: Chatwoot does not always send it.
                new() { Id = 1, MessageType = MessageType.Incoming, SenderName = "Carlinhos", OriginalText = "Oi, sou o Carlos Pereira. Carlinhos pra família" },
                new() { Id = 2, MessageType = MessageType.Outgoing, SenderName = "Beatriz", OriginalText = "Olá Carlos, aqui é a Beatriz. Liga 11 99999-8888" },
                new() { Id = 3, MessageType = MessageType.Outgoing, OriginalText = "texto novo", MaskedText = "já mascarado" },
                new() { Id = 4, MessageType = MessageType.Incoming, OriginalText = null },
            ],
        };
        var result = new MaskResult();

        MaskService.MaskConversation(conversation, agentNames: ["Beatriz Alves"], companyNames: [], force: false, result);

        Assert.Equal("Oi, sou o [CLIENTE] [CLIENTE]. [CLIENTE] pra família", conversation.Messages[0].MaskedText);
        Assert.Equal("Olá [CLIENTE], aqui é a [AGENTE]. Liga [TELEFONE]", conversation.Messages[1].MaskedText);
        Assert.Equal("já mascarado", conversation.Messages[2].MaskedText);
        Assert.Null(conversation.Messages[3].MaskedText);
        Assert.Equal(2, result.Messages);
        Assert.Equal(0, result.FlaggedMessages);
    }

    [Theory]
    [InlineData("Bem-vindo à Acme Sistemas!", "Bem-vindo à [NOME_EMPRESA]!")]
    [InlineData("o ACME-SISTEMAS", "o [NOME_EMPRESA]")]
    [InlineData("uso o AcmeSistemas e o Acme", "uso o [NOME_EMPRESA] e o [NOME_EMPRESA]")]
    [InlineData("o sistema Gestão Fácil está", "o sistema [NOME_EMPRESA] está")]
    [InlineData("gestao facil", "[NOME_EMPRESA]")]
    [InlineData("Acmeline não é a empresa", "Acmeline não é a empresa")]
    public void Replaces_company_names_as_whole_phrases(string input, string expected)
    {
        var names = new KnownNames([], [], Company: ["Acme", "Acme Sistemas", "Gestão Fácil"]);

        Assert.Equal(expected, PiiMasker.Mask(input, names));
    }

    [Fact]
    public void Company_names_are_replaced_before_customer_and_agent_names()
    {
        // Unnamed WhatsApp contacts are often saved as the company/system name.
        var names = new KnownNames(Customers: ["Acme Suporte Maria"], Agents: ["Atendimento Acme"], Company: ["Acme"]);

        var masked = PiiMasker.Mask("Olá Maria, aqui é o Atendimento da Acme", names);

        Assert.Equal("Olá [CLIENTE], aqui é o [AGENTE] da [NOME_EMPRESA]", masked);
    }

    [Fact]
    public void Company_name_inside_email_or_url_keeps_email_and_url_placeholders()
    {
        var names = new KnownNames([], [], Company: ["Acme"]);

        Assert.Equal("[EMAIL] ou [URL]", PiiMasker.Mask("suporte@acme.com.br ou https://acme.com.br/ajuda", names));
    }

    [Theory]
    [InlineData("**+55 4799999-8888 - Jonas Oliveira:**\nbom dia, o sistema ", "**[TELEFONE] - [CLIENTE]:**\nbom dia, o sistema ")]
    [InlineData("**+55 4799998888 - Ana - Financeiro Loja Centro:**\nok", "**[TELEFONE] - [CLIENTE]:**\nok")]
    [InlineData("**(47) 99999-8888 - Zé:**\noi", "**[TELEFONE] - [CLIENTE]:**\noi")]
    public void Masks_whatsapp_group_participant_header(string input, string expected)
    {
        var masked = PiiMasker.Mask(input, KnownNames.None);

        Assert.Equal(expected, masked);
        Assert.Empty(PiiDetector.Detect(masked));
        Assert.Equal(masked, PiiMasker.Mask(masked, KnownNames.None));
    }

    [Fact]
    public void Group_participant_names_are_masked_in_other_messages_too()
    {
        var conversation = new Conversation
        {
            Id = 1,
            ContactName = "Grupo Suporte Loja",
            Messages =
            [
                new() { Id = 1, MessageType = MessageType.Incoming, OriginalText = "**+55 4799999-8888 - Jonas Oliveira:**\no app travou" },
                new() { Id = 2, MessageType = MessageType.Outgoing, SenderName = "Beatriz", OriginalText = "Jonas, pode reiniciar?" },
            ],
        };

        MaskService.MaskConversation(conversation, ["Beatriz"], [], force: false, new MaskResult());

        Assert.Equal("[CLIENTE], pode reiniciar?", conversation.Messages[1].MaskedText);
    }

    [Fact]
    public void Detector_flags_group_header_that_still_has_a_name()
    {
        Assert.Contains("[NOME_PARTICIPANTE]", PiiDetector.Detect("**[TELEFONE] - Jonas Oliveira:**\noi"));
        Assert.Empty(PiiDetector.Detect("**[TELEFONE] - [CLIENTE]:**\noi"));
    }

    [Fact]
    public void Detector_reports_kinds_but_not_values()
    {
        var found = PiiDetector.Detect("ligue 11 99999-8888 ou mande para a@b.com");

        Assert.Contains("[TELEFONE]", found);
        Assert.Contains("[EMAIL]", found);
        Assert.DoesNotContain(found, f => f.Contains("9999"));
    }
}
