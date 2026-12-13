using FluentAssertions;
using Installer.Core.Packs;

namespace Installer.UnitTests;

/// <summary>
/// What a society pack hands mysqldump as the table. Runs everywhere; the live round trip
/// (<see cref="PackLiveTests"/>) only runs where a MySQL server and its clients are present.
/// </summary>
public sealed class MySqlAccessArgumentTests
{
    [Theory]
    [InlineData("fa_voucher")]
    [InlineData("SB_AccountMaster")]
    [InlineData("pk_live_1846ded2")]
    public void A_plain_table_goes_to_mysqldump_as_itself_never_in_backticks(string table)
    {
        // mysqldump reads its table arguments as names, not SQL: `t` is a table called "`t`".
        MySqlAccess.DumpTableArgument(table).Should().Be(table);
    }

    [Theory]
    [InlineData("`fa_voucher`")]
    [InlineData("fa voucher")]
    [InlineData("fa_voucher;drop")]
    [InlineData("")]
    public void Anything_but_a_plain_table_name_is_refused_before_a_command_line(string table)
    {
        var act = () => MySqlAccess.DumpTableArgument(table);

        act.Should().Throw<ArgumentException>();
    }
}
