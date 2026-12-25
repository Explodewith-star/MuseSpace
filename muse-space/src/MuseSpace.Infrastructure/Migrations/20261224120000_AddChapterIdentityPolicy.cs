using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;
namespace MuseSpace.Infrastructure.Migrations;
[DbContext(typeof(MuseSpaceDbContext))]
[Migration("20261224120000_AddChapterIdentityPolicy")]
public sealed class AddChapterIdentityPolicy:Migration
{
    protected override void Up(MigrationBuilder m){
        m.AddColumn<string>("IdentityPolicyJson","chapters",type:"text",nullable:true);
        m.AddColumn<bool>("IdentityPolicyStale","chapters",type:"boolean",nullable:false,defaultValue:false);
    }
    protected override void Down(MigrationBuilder m){m.DropColumn("IdentityPolicyJson","chapters");m.DropColumn("IdentityPolicyStale","chapters");}
}
