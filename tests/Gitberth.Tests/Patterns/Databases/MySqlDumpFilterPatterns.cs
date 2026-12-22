namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Databases/MySqlDumpFilter.cs: a DEFINER clause, and the lines that name a dump's database.</summary>
public sealed class MySqlDumpFilterPatterns : IPatternTable
{
    private const string Type = "Gitberth.Databases.MySqlDumpFilter";

    public static IEnumerable<PatternCase> Cases =>
    [
        // DEFINER = user@host, each part backquoted, single- or double-quoted (a doubled quote inside it its own) or bare, and
        // one blank after it.
        PatternCase.For(Type, "DefinerPattern", "5ffac708")
            .Matches("DEFINER=`root`@`localhost` ", ("0", "DEFINER=`root`@`localhost` "))
            .Matches("/*!50017 DEFINER=`admin`@`%`*/", ("0", "DEFINER=`admin`@`%`"))
            .Matches("CREATE DEFINER = 'a''b'@'10.0.0.%' PROCEDURE", ("0", "DEFINER = 'a''b'@'10.0.0.%' "))
            .Matches("definer=root@localhost SQL", ("0", "definer=root@localhost "))
            .Matches("DEFINER=`we``ird`@`h` x", ("0", "DEFINER=`we``ird`@`h` "))
            .FindsAll("a DEFINER=`x`@`y` b DEFINER=`z`@`w`", "DEFINER=`x`@`y` ", "DEFINER=`z`@`w`")
            .Rejects("DEFINER=CURRENT_USER")
            .Rejects("SQL SECURITY DEFINER */")
            .Rejects("DEFINER=`x`"),
        // USE `name`; as a dump of one database made with --databases has it.
        PatternCase.For(Type, "UsePattern", "693c455f")
            .Matches("USE `shop_prod`;", ("name", "`shop_prod`"))
            .Matches("use shop;", ("name", "shop"))
            .Matches("USE `we``ird`;", ("name", "`we``ird`"))
            .Rejects("USE")
            .Rejects("USER `x`;")
            .Rejects("-- USE `x`;")
            .Rejects("SELECT 1; USE `x`;"),
        // CREATE DATABASE (or SCHEMA), with mysqldump's /*!32312 IF NOT EXISTS*/ or a plain IF NOT EXISTS.
        PatternCase.For(Type, "CreateDatabasePattern", "c1849bbc")
            .Matches("CREATE DATABASE /*!32312 IF NOT EXISTS*/ `shop_prod` /*!40100 DEFAULT CHARACTER SET utf8mb4 */;", ("name", "`shop_prod`"))
            .Matches("CREATE SCHEMA IF NOT EXISTS shop;", ("name", "shop"))
            .Matches("create database `a`", ("name", "`a`"))
            .Rejects("CREATE TABLE `shop`")
            .Rejects("CREATE DATABASEX `a`")
            .Rejects("-- CREATE DATABASE `a`"),
    ];
}
