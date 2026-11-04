using Microsoft.Xna.Framework;
using Rockwall;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Engine.Entities.BrushEntities
{
    [EntityDescriptor("Detail brush: drawn and collided like the world but left out of the BSP/vis split (trim, ornaments).")]
    public class FuncDetail : BrushEntity
    {
        public FuncDetail() 
        {
        }
    }
}
