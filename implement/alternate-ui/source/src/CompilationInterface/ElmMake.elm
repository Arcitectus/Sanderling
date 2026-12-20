module CompilationInterface.ElmMake exposing (..)

{-| For documentation of the compilation interface, see <https://github.com/pine-vm/pine/blob/v0.6.1/guide/customizing-elm-app-builds-with-compilation-interfaces.md#compilationinterfaceelmmake-module>
-}

import Basics


elm_make____src_Frontend_Main_elm : { debug : { utf8 : String }, utf8 : String }
elm_make____src_Frontend_Main_elm =
    { utf8 = "The compiler replaces this declaration."
    , debug = { utf8 = "The compiler replaces this declaration." }
    }
