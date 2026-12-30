/*	For the account the web app runs as.  It can run the procedures in the Web schema, and run queries as the users that hold the web app's
	permission levels - see Script.PostDeployment1.sql.  It needs no other role. */
CREATE ROLE WebApp
