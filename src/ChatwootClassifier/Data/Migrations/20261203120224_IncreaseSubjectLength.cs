using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChatwootClassifier.Data.Migrations
{
    /// <summary>
    /// Widens classifications.subject from 200 to 500 characters (the prompt allows up to 50 words).
    /// Postgres cannot change the type of a column used by a view, so vw_classification is dropped and recreated.
    /// </summary>
    public partial class IncreaseSubjectLength : Migration
    {
        // Same definition as AddContactAndUserToClassificationView.
        private const string CreateView = """
            CREATE VIEW vw_classification AS
            SELECT c.id            AS conversation_id,
                   c.created_at,
                   c.inbox_id,
                   cl.status,
                   cl.category,
                   cl.confidence,
                   cl.subject,
                   cl.classified_at,
                   (SELECT m.sender_name
                      FROM messages m
                     WHERE m.conversation_id = c.id
                       AND lower(m.sender_type) = 'contact'
                       AND m.sender_name IS NOT NULL
                     ORDER BY m.created_at, m.id
                     LIMIT 1)      AS contact,
                   (SELECT string_agg(u.sender_name, ', ' ORDER BY u.first_at)
                      FROM (SELECT m.sender_name, min(m.created_at) AS first_at
                              FROM messages m
                             WHERE m.conversation_id = c.id
                               AND lower(m.sender_type) = 'user'
                               AND m.sender_name IS NOT NULL
                             GROUP BY m.sender_name) u) AS agents
            FROM conversations c
            JOIN classifications cl ON cl.conversation_id = c.id;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW IF EXISTS vw_classification;");

            migrationBuilder.AlterColumn<string>(
                name: "subject",
                table: "classifications",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.Sql(CreateView);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW IF EXISTS vw_classification;");

            // Longer subjects would make the ALTER fail: cut them to the old limit first.
            migrationBuilder.Sql("UPDATE classifications SET subject = left(subject, 200) WHERE length(subject) > 200;");

            migrationBuilder.AlterColumn<string>(
                name: "subject",
                table: "classifications",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500,
                oldNullable: true);

            migrationBuilder.Sql(CreateView);
        }
    }
}
