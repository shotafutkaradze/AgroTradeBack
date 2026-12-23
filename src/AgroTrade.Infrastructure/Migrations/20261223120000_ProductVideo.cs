using AgroTrade.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgroTrade.Infrastructure.Migrations;

[DbContext(typeof(AgroTradeDbContext))]
[Migration("20261223120000_ProductVideo")]
public class ProductVideo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<string>("VideoUrl", "Products", type: "text", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn("VideoUrl", "Products");
}
