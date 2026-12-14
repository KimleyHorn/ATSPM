namespace MOE.Common.Migrations
{
    using System;
    using System.Data.Entity.Migrations;
    
    public partial class AddSignalPort : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Signals", "Port", c => c.Int());
        }
        
        public override void Down()
        {
            DropColumn("dbo.Signals", "Port");
        }
    }
}
