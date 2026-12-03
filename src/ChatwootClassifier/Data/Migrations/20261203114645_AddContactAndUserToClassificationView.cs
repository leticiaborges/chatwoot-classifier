using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChatwootClassifier.Data.Migrations
{
    /// <summary>
    /// Adds who took part in the conversation to vw_classification:
    /// contact = first sender of type contact; agents = every sender of type user, comma-separated, in order of first message.
    /// These are personal data (names); ExportService applies the same rules.
    /// </summary>
    public partial class AddContactAndUserToClassificationView : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // New columns are appended, so CREATE OR REPLACE keeps the existing ones as they are.
            migrationBuilder.Sql("""
                CREATE OR REPLACE VIEW vw_classification AS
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
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Columns cannot be removed with CREATE OR REPLACE: drop and recreate the previous version.
            migrationBuilder.Sql("""
                DROP VIEW IF EXISTS vw_classification;
                CREATE VIEW vw_classification AS
                SELECT c.id            AS conversation_id,
                       c.created_at,
                       c.inbox_id,
                       cl.status,
                       cl.category,
                       cl.confidence,
                       cl.subject,
                       cl.classified_at
                FROM conversations c
                JOIN classifications cl ON cl.conversation_id = c.id;
                """);
        }
    }
}
