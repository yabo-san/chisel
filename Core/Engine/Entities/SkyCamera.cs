using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Engine.Entities
{
    [EntityDescriptor("Viewpoint of the 3D skybox: sky surfaces show the world as seen from here. Place one in the skybox room.")]
    public class SkyCamera : WorldEntity
    {
        public static WorldEntity activeSkyCamera;

        public SkyCamera()
        {
            activeSkyCamera = this;
        }
    }
}
