
connectionString="mongodb://myuser:mypassword@localhost:27017/?authSource=admin&readPreference=primary&directConnection=true&ssl=false"
dataFiles="/docker-entrypoint-initdb.d/Data"

for file in $(find "${dataFiles}" -name '*.json')
do
	IFS='/'
	read -a components <<< "${file}"
	
	componentCount=${#components[*]}
	
	db=${components[componentCount-2]}
	filename=${components[componentCount-1]}
	collection="${filename%.*}"
	path="${dataFiles}/${db}/${filename}"
	
	mongoimport --uri "${connectionString}" --drop --jsonArray --db "${db}" --collection "${collection}" --file "${path}"
		
done